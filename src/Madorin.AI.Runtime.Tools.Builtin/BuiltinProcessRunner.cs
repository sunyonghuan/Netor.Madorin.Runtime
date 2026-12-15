using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Tools.Builtin;

/// <summary>Starts a pinned executable without shell expansion and enforces bounded process I/O.</summary>
internal static class BuiltinProcessRunner
{
    private const int MaxArgumentCount = 128;
    private const int MaxArgumentLength = 8192;
    private const int MaxEnvironmentVariables = 128;
    private const int MaxInputBytes = 1024 * 1024;
    private const int MaxOutputBytesPerStream = 1024 * 1024;
    private const int MaxTotalOutputBytes = 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: false);

    public static PinnedExecutable ResolveAndPinExecutable(
        string requested,
        IReadOnlyList<string> allowedExecutables)
    {
        ArgumentNullException.ThrowIfNull(allowedExecutables);
        requested = NormalizeRequestedExecutable(requested);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        if (allowedExecutables.Count == 0)
        {
            throw new UnauthorizedAccessException("No executable is allowed by the effective Grant.");
        }

        string executablePath;
        if (Path.IsPathFullyQualified(requested))
        {
            executablePath = Path.GetFullPath(requested);
            if (!allowedExecutables
                .Where(Path.IsPathFullyQualified)
                .Select(Path.GetFullPath)
                .Contains(executablePath, comparer))
            {
                throw new UnauthorizedAccessException(
                    "The requested executable path is not in the effective allowlist.");
            }
        }
        else
        {
            if (requested.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
                || requested.Contains(':', StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    "Relative executable paths are not allowed.");
            }

            if (!allowedExecutables
                .Where(static item => !Path.IsPathFullyQualified(item))
                .Contains(requested, comparer))
            {
                throw new UnauthorizedAccessException(
                    "The requested executable name is not in the effective allowlist.");
            }

            executablePath = FindOnRuntimePath(requested);
        }

        return PinExecutable(executablePath);
    }

    internal static string NormalizeRequestedExecutable(string requested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        if (Path.IsPathFullyQualified(requested))
        {
            var normalized = requested.Replace('\\', '/');
            if (normalized.StartsWith("//", StringComparison.Ordinal)
                || normalized.StartsWith("/dev/", StringComparison.Ordinal)
                || normalized.StartsWith("/proc/", StringComparison.Ordinal)
                || normalized.StartsWith("/sys/", StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    "UNC, device, and platform special executable paths are not allowed.");
            }

            return Path.GetFullPath(requested);
        }

        if (requested.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || requested.Contains(':', StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(requested), requested, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Relative executable paths are not allowed.");
        }

        return requested;
    }

    public static PinnedExecutable ResolveAndPinFirstAvailable(
        IReadOnlyList<string> executableNames)
    {
        ArgumentNullException.ThrowIfNull(executableNames);
        foreach (var executableName in executableNames)
        {
            try
            {
                return PinExecutable(FindOnRuntimePath(executableName));
            }
            catch (FileNotFoundException)
            {
            }
        }

        throw new FileNotFoundException(
            $"None of the required executables were found: {string.Join(", ", executableNames)}.");
    }

    public static string[] ParseArguments(System.Text.Json.JsonElement arguments)
    {
        if (!arguments.TryGetProperty("arguments", out var property))
        {
            return [];
        }

        if (property.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw new ArgumentException("Tool argument 'arguments' must be an array.");
        }

        var values = property.EnumerateArray()
            .Select(static item => item.ValueKind == System.Text.Json.JsonValueKind.String
                ? item.GetString()
                    ?? throw new ArgumentException("Process arguments cannot be null.")
                : throw new ArgumentException("Every process argument must be a string."))
            .ToArray();
        if (values.Length > MaxArgumentCount || values.Any(static value => value.Length > MaxArgumentLength))
        {
            throw new ArgumentException("The process argument limit was exceeded.");
        }

        return values;
    }

    public static IReadOnlyDictionary<string, string> BuildEnvironment(
        System.Text.Json.JsonElement arguments,
        IReadOnlyList<string>? allowedVariables,
        bool inheritAll = false)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var allowed = (allowedVariables ?? []).ToHashSet(comparer);
        if (!inheritAll && allowed.Count > MaxEnvironmentVariables)
        {
            throw new InvalidDataException("The environment variable allowlist is too large.");
        }

        var result = new Dictionary<string, string>(comparer);
        if (inheritAll)
        {
            foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
            {
                if (item.Key is string name && item.Value is string value)
                {
                    ValidateEnvironmentName(name);
                    result[name] = value;
                }
            }
        }
        else
        {
            foreach (var name in allowed)
            {
                ValidateEnvironmentName(name);
                var inherited = Environment.GetEnvironmentVariable(name);
                if (inherited is not null)
                {
                    result[name] = inherited;
                }
            }
        }

        if (!arguments.TryGetProperty("environment", out var property))
        {
            return result;
        }

        if (property.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new ArgumentException("Tool argument 'environment' must be an object.");
        }

        foreach (var item in property.EnumerateObject())
        {
            ValidateEnvironmentName(item.Name);
            if (!inheritAll && !allowed.Contains(item.Name))
            {
                throw new UnauthorizedAccessException(
                    $"Environment variable '{item.Name}' is not allowed by the effective Grant.");
            }

            if (item.Value.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw new ArgumentException(
                    $"Environment variable '{item.Name}' must have a string value.");
            }

            result[item.Name] = item.Value.GetString() ?? string.Empty;
        }

        return result;
    }

    internal static string[] ParseRequestedEnvironmentVariableNames(
        System.Text.Json.JsonElement arguments)
    {
        if (!arguments.TryGetProperty("environment", out var property))
        {
            return [];
        }

        if (property.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new ArgumentException("Tool argument 'environment' must be an object.");
        }

        var names = new List<string>();
        foreach (var item in property.EnumerateObject())
        {
            ValidateEnvironmentName(item.Name);
            if (item.Value.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw new ArgumentException(
                    $"Environment variable '{item.Name}' must have a string value.");
            }

            names.Add(item.Name);
        }

        if (names.Count > MaxEnvironmentVariables)
        {
            throw new InvalidDataException("The environment variable limit was exceeded.");
        }

        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        return names.Distinct(comparer).Order(comparer).ToArray();
    }

    public static string[] CreateAllowedEnvironmentVariableNames(
        System.Text.Json.JsonElement arguments,
        IEnumerable<string> inheritedVariableNames)
    {
        ArgumentNullException.ThrowIfNull(inheritedVariableNames);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var names = ParseRequestedEnvironmentVariableNames(arguments)
            .Concat(inheritedVariableNames)
            .Distinct(comparer)
            .Order(comparer)
            .ToArray();
        if (names.Length > MaxEnvironmentVariables)
        {
            throw new InvalidDataException("The environment variable allowlist is too large.");
        }

        return names;
    }

    public static string? ParseStandardInput(
        System.Text.Json.JsonElement arguments,
        string propertyName = "stdin")
    {
        if (!arguments.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new ArgumentException($"Tool argument '{propertyName}' must be a string.");
        }

        var value = property.GetString() ?? string.Empty;
        ValidateStandardInput(value);
        return value;
    }

    public static void ValidateStandardInput(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Utf8.GetByteCount(value) > MaxInputBytes)
        {
            throw new InvalidDataException("Process standard input exceeds the 1 MB limit.");
        }
    }

    public static async Task<ProcessOutput> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string? standardInput,
        Encoding encoding,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = encoding,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var variable in environment)
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        // Windows 上用 Job Object 约束整棵进程树：取消或超时后，脱离父进程的后代也会随 Job 结束。
        using var job = WindowsJobObject.TryCreate();
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The process could not be started.");
            }

            job?.Assign(process);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"The process '{executablePath}' could not be started in '{workingDirectory}': {ex.Message}",
                ex);
        }

        var outputBudget = new OutputBudget(MaxTotalOutputBytes);
        var stdoutBuffer = new ArrayBufferWriter<byte>();
        var stderrBuffer = new ArrayBufferWriter<byte>();
        Task<BoundedOutput>? stdoutTask = null;
        Task<BoundedOutput>? stderrTask = null;
        try
        {
            stdoutTask = ReadBoundedAsync(process.StandardOutput.BaseStream, outputBudget, stdoutBuffer, ct);
            stderrTask = ReadBoundedAsync(process.StandardError.BaseStream, outputBudget, stderrBuffer, ct);
            var inputTask = WriteInputAsync(process, standardInput, ct);
            var waitTask = process.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask, inputTask, waitTask).ConfigureAwait(false);
            return BuildOutput(
                process,
                encoding,
                await stdoutTask,
                await stderrTask,
                timedOut: false);
        }
        catch (OperationCanceledException)
        {
            // 令牌触发（本地超时或外部取消）：结束进程树并带回已捕获的输出，
            // 由调用方根据自身令牌区分超时与取消。
            job?.Dispose();
            TryKillProcessTree(process);
            await WaitForExitBrieflyAsync(process).ConfigureAwait(false);
            await WaitBrieflyForStreamsAsync(
                stdoutTask ?? Task.FromResult(new BoundedOutput(default, false)),
                stderrTask ?? Task.FromResult(new BoundedOutput(default, false))).ConfigureAwait(false);
            return BuildOutput(
                process,
                encoding,
                new BoundedOutput(stdoutBuffer.WrittenMemory, IsTruncated: false),
                new BoundedOutput(stderrBuffer.WrittenMemory, IsTruncated: false),
                timedOut: true);
        }
        catch
        {
            job?.Dispose();
            TryKillProcessTree(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }

            throw;
        }
    }

    private static ProcessOutput BuildOutput(
        Process process,
        Encoding encoding,
        BoundedOutput stdout,
        BoundedOutput stderr,
        bool timedOut)
    {
        var exited = false;
        try
        {
            exited = process.HasExited;
        }
        catch (InvalidOperationException)
        {
        }

        return new ProcessOutput(
            timedOut ? -1 : exited ? process.ExitCode : -1,
            DecodeSafely(encoding, stdout.Content.Span),
            DecodeSafely(encoding, stderr.Content.Span),
            stdout.IsTruncated,
            stderr.IsTruncated,
            timedOut);
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    /// <summary>结束进程后短暂等待其退出，避免因残留句柄拖住调用。</summary>
    private static async Task WaitForExitBrieflyAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    /// <summary>进程结束后短暂等待输出流收尾；超时则按已捕获内容返回。</summary>
    private static async Task WaitBrieflyForStreamsAsync(Task stdoutTask, Task stderrTask)
    {
        try
        {
            await Task.WhenAll(
                    IgnoreCancellationAsync(stdoutTask),
                    IgnoreCancellationAsync(stderrTask))
                .WaitAsync(TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private static PinnedExecutable PinExecutable(string executablePath)
    {
        var path = Path.GetFullPath(executablePath);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The allowlisted executable was not found.", path);
        }

        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
        {
            // Windows app execution aliases may expose a reparse point without a
            // filesystem target. They are valid shell launchers and must remain usable.
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                path = Path.GetFullPath(target.FullName);
            }
        }

        if (!File.Exists(path) || Directory.Exists(path))
        {
            throw new FileNotFoundException("The executable target was not found.", path);
        }

        return new PinnedExecutable(path, BuiltinFsHandle.Open(path, isDirectory: false));
    }

    internal static string FindOnRuntimePath(string executableName)
    {
        var candidates = OperatingSystem.IsWindows()
            && string.IsNullOrEmpty(Path.GetExtension(executableName))
                ? new[] { executableName, $"{executableName}.exe" }
                : [executableName];
        var runtimePath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in runtimePath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in candidates)
            {
                var path = Path.Join(directory.Trim().Trim('"'), candidate);
                if (!File.Exists(path) || Directory.Exists(path))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(path);
                if (TryResolveExecutableTarget(fullPath, out var resolved))
                {
                    return resolved;
                }
            }
        }

        throw new FileNotFoundException(
            $"Executable '{executableName}' was not found on the Runtime PATH.");
    }

    /// <summary>
    /// 解析符号链接/reparse point；Windows 应用执行别名没有可解析的真实目标，
    /// 在 UseShellExecute=false 下无法启动，跳过它继续在 PATH 中查找真实可执行文件。
    /// </summary>
    private static bool TryResolveExecutableTarget(string path, out string resolved)
    {
        resolved = path;
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0 && info.LinkTarget is null)
            {
                return true;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null)
            {
                return false;
            }

            resolved = Path.GetFullPath(target.FullName);
            return File.Exists(resolved) && !Directory.Exists(resolved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<BoundedOutput> ReadBoundedAsync(
        Stream stream,
        OutputBudget totalBudget,
        ArrayBufferWriter<byte> output,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return new BoundedOutput(output.WrittenMemory, IsTruncated: false);
            }

            var streamRemaining = MaxOutputBytesPerStream - output.WrittenCount;
            var accepted = totalBudget.Reserve(Math.Min(read, streamRemaining));
            if (accepted > 0)
            {
                output.Write(buffer.AsSpan(0, accepted));
            }

            if (accepted < read)
            {
                // 预算耗尽后继续读但丢弃，让进程自然结束，而不是提前杀掉正常的大输出命令。
                await DrainAsync(stream, buffer, ct).ConfigureAwait(false);
                return new BoundedOutput(output.WrittenMemory, IsTruncated: true);
            }
        }
    }

    private static async Task DrainAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken ct)
    {
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }
        }
    }

    private static async Task WriteInputAsync(
        Process process,
        string? standardInput,
        CancellationToken ct)
    {
        if (standardInput is not null)
        {
            try
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), ct)
                    .ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // 进程不读 stdin 就退出时管道已断，这不是执行失败。
            }
        }

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    /// <summary>按指定编码解码输出，并去掉截断产生的末尾不完整多字节序列。</summary>
    internal static string DecodeSafely(Encoding encoding, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var decoder = encoding.GetDecoder();
        var charCount = decoder.GetCharCount(bytes, flush: false);
        var chars = new char[charCount];
        decoder.GetChars(bytes, chars, flush: false);
        return new string(chars);
    }

    private static void ValidateEnvironmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains('=', StringComparison.Ordinal)
            || name.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("An environment variable name is invalid.", nameof(name));
        }
    }

    public sealed class PinnedExecutable(string path, SafeFileHandle handle) : IDisposable
    {
        public SafeFileHandle Handle { get; } = handle;

        public string Path { get; } = path;

        public void Dispose() => Handle.Dispose();
    }

    public sealed record ProcessOutput(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        bool StandardOutputTruncated,
        bool StandardErrorTruncated,
        bool TimedOut = false);

    private sealed record BoundedOutput(ReadOnlyMemory<byte> Content, bool IsTruncated);

    private sealed class OutputBudget(int availableBytes)
    {
        private int _availableBytes = availableBytes;

        public int Reserve(int requestedBytes)
        {
            while (true)
            {
                var observed = Volatile.Read(ref _availableBytes);
                if (observed <= 0)
                {
                    return 0;
                }

                var reserved = Math.Min(requestedBytes, observed);
                if (Interlocked.CompareExchange(ref _availableBytes, observed - reserved, observed) == observed)
                {
                    return reserved;
                }
            }
        }
    }
}
