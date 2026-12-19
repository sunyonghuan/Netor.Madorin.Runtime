using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Services.Memory;
using Madorin.AI.Runtime.Services.Prompt;
using Madorin.AI.Runtime.Services.Tools;

namespace Madorin.AI.Runtime.Server;

public sealed record LocalRuntimeOptions(
    string WorkspaceRoot,
    string DataDirectory,
    string LogDirectory,
    string RuntimeInstanceId,
    Func<NextTurnSelection, IRuntimeProviderAdapter> ProviderResolver)
{
    /// <summary>Prebuilt memory service shared by standalone Runtime composition and REPL commands.</summary>
    public MemoryFileService? MemoryFiles { get; init; }

    public string? MemoryUserHome { get; init; }

    /// <summary>Local interactive authority used by standalone Runtime executions.</summary>
    public IToolConsentHandler? ToolConsentHandler { get; init; }

    /// <summary>
    /// Process-level switch for loading AGENTS.md from the workspace root.
    /// Independent CLI mode defaults to disabled.
    /// </summary>
    public WorkspaceInstructionsState? WorkspaceInstructionsState { get; init; }

    public RuntimeLimits RuntimeLimits { get; init; } = new();

    public long MaxGlobalBlobBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    public TimeSpan WorkspaceLockTimeout { get; init; } = TimeSpan.Zero;

    /// <summary>已确认事件在 SQLite Outbox 中的最长保留时间。</summary>
    public TimeSpan OutboxRetention { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>终态 Run 的附属索引在 SQLite 中的最长保留时间。</summary>
    public TimeSpan RunIndexRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>后台历史清理任务的执行间隔。</summary>
    public TimeSpan HistoryCleanupInterval { get; init; } = TimeSpan.FromMinutes(1);

    public RuntimeDiagnosticLogLevel MinimumLogLevel { get; init; } =
        RuntimeDiagnosticLogLevel.Information;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Additional host Skill directories, appended after automatic sources.</summary>
    public IReadOnlyList<SkillSourceDescriptor>? SkillSources { get; init; }

    /// <summary>
    /// Per-Runtime worker supervisor. When null, <see cref="LocalRuntime"/> creates one.
    /// </summary>
    public IProviderWorkerSupervisor? WorkerSupervisor { get; init; }
}
