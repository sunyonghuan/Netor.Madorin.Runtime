namespace Madorin.AI.Runtime.Server.ProviderWorkers;

/// <summary>
/// 第 9 节崩溃滑动窗口：30s 内 ≥ 3 次非停止顺序退出后熔断，冷却期满后自动半开允许重新拉起。
/// </summary>
internal sealed class ProviderWorkerCrashFuse
{
    internal const int WindowSeconds = 30;
    internal const int Threshold = 3;
    internal const int CooldownSeconds = 60;

    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private readonly Queue<DateTimeOffset> _crashes = new();
    private bool _fused;
    private DateTimeOffset _fusedAt;

    public ProviderWorkerCrashFuse(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsFused
    {
        get
        {
            lock (_sync)
            {
                if (!_fused)
                {
                    return false;
                }

                var cooldown = TimeSpan.FromSeconds(CooldownSeconds);
                if (_timeProvider.GetUtcNow() - _fusedAt < cooldown)
                {
                    return true;
                }

                _fused = false;
                _crashes.Clear();
                return false;
            }
        }
    }

    public bool RecordCrash()
    {
        lock (_sync)
        {
            if (_fused)
            {
                return true;
            }

            var now = _timeProvider.GetUtcNow();
            _crashes.Enqueue(now);
            var cutoff = now - TimeSpan.FromSeconds(WindowSeconds);
            while (_crashes.Count > 0 && _crashes.Peek() < cutoff)
            {
                _crashes.Dequeue();
            }

            if (_crashes.Count >= Threshold)
            {
                _fused = true;
                _fusedAt = now;
            }

            return _fused;
        }
    }
}
