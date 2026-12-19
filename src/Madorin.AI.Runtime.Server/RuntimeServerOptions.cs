using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Server.ProviderWorkers;
using Madorin.AI.Runtime.Services.Prompt;

namespace Madorin.AI.Runtime.Server;

public sealed record RuntimeServerOptions
{
    public RuntimeServerOptions(string workspaceRoot)
    {
        WorkspaceRoot = workspaceRoot;
        DataDirectory = Path.Combine(workspaceRoot, ".madorin");
        ConfigDirectory = Path.Combine(DataDirectory, "config");
        LogDirectory = Path.Combine(DataDirectory, "logs");
    }

    public RuntimeServerOptions(
        string workspaceRoot,
        string dataDirectory,
        string configDirectory,
        string logDirectory,
        string instanceId,
        string pipePrefix,
        int maxConcurrentRuns)
        : this(workspaceRoot)
    {
        DataDirectory = dataDirectory;
        ConfigDirectory = configDirectory;
        LogDirectory = logDirectory;
        InstanceId = instanceId;
        PipePrefix = pipePrefix;
        MaxConcurrentRuns = maxConcurrentRuns;
    }

    public string WorkspaceRoot { get; init; }

    public string DataDirectory { get; init; }

    public string ConfigDirectory { get; init; }

    public string LogDirectory { get; init; }

    public string InstanceId { get; init; } = string.Empty;

    public string PipePrefix { get; init; } = "madorin.ai.runtime";

    public int MaxConcurrentRuns { get; init; } = 4;

    public int MaxConcurrentRunsPerProvider { get; init; } = 4;

    public int MaxConcurrentRunsPerSession { get; init; } = 1;

    /// <summary>
    /// Run 不活动超时：连续该时长没有任何运行事件才判定超时，不是 Run 的总时长预算。
    /// 等待工具执行、审批或凭据期间暂停计时，恢复运行后重新获得完整窗口。
    /// </summary>
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromMinutes(30);

    public int HeartbeatIntervalSeconds { get; init; } = 15;

    public TimeSpan HostLeaseTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>已确认事件在 SQLite Outbox 中的最长保留时间。</summary>
    public TimeSpan OutboxRetention { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>终态 Run 的附属索引在 SQLite 中的最长保留时间。</summary>
    public TimeSpan RunIndexRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>后台历史清理任务的执行间隔。</summary>
    public TimeSpan HistoryCleanupInterval { get; init; } = TimeSpan.FromMinutes(1);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public RuntimeDiagnosticLogLevel MinimumLogLevel { get; init; } =
        RuntimeDiagnosticLogLevel.Information;

    public TimeSpan HandshakeClockSkew { get; init; } = TimeSpan.FromSeconds(30);

    public RuntimeLimits BlobLimits { get; init; } = new();

    public long MaxGlobalBlobBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    /// <summary>Handshake secret captured when the server starts; null means read the environment.</summary>
    public string? HandshakeSecret { get; init; }

    public string? MemoryUserHome { get; init; }

    public Func<NextTurnSelection, IRuntimeProviderAdapter>? ProviderResolver { get; init; }

    public IProviderWorkerSupervisor? WorkerSupervisor { get; init; }

    /// <summary>
    /// Process-level switch for loading AGENTS.md from the workspace root.
    /// Host mode defaults to enabled.
    /// </summary>
    public WorkspaceInstructionsState? WorkspaceInstructionsState { get; init; }

}
