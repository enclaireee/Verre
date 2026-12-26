namespace Cove.Core.Shell;

/// <summary>
/// Pure-logic burst protection and timing policy for OS work-area recovery after
/// Modern Standby / S3 wake, display power-on, or Explorer AppBar recalculations.
/// Prevents infinite feedback loops if Explorer or a third-party AppBar repeatedly
/// fights SPI_SETWORKAREA while still permitting normal multi-stage wake bursts.
/// </summary>
public sealed class WorkAreaRecoveryGuard
{
    public const int DefaultDebounceMs = 150;

    /// <summary>
    /// Bounded cumulative checkpoint delays (ms) after a wake/unlock/display event
    /// to catch asynchronous Windows 11 XAML taskbar layout passes without polling.
    /// </summary>
    public static readonly int[] PostWakeCheckpointsMs = [250, 800, 2000];

    private readonly int _maxReappliesPerWindow;
    private readonly long _windowMs;
    private readonly long _cooldownMs;
    private readonly Queue<long> _recentTicks = new();
    private long _cooldownUntilTick;

    public WorkAreaRecoveryGuard(
        int maxReappliesPerWindow = 8,
        long windowMs = 2000,
        long cooldownMs = 1500)
    {
        _maxReappliesPerWindow = Math.Max(1, maxReappliesPerWindow);
        _windowMs = Math.Max(100, windowMs);
        _cooldownMs = Math.Max(100, cooldownMs);
    }

    /// <summary>
    /// Returns true if a work-area reapply is permitted at <paramref name="nowTickMs"/>;
    /// returns false and activates a brief cooldown if the burst limit is exceeded.
    /// </summary>
    public bool TryConsume(long nowTickMs)
    {
        if (nowTickMs < _cooldownUntilTick)
            return false;

        long cutoff = nowTickMs - _windowMs;
        while (_recentTicks.Count > 0 && _recentTicks.Peek() < cutoff)
            _recentTicks.Dequeue();

        if (_recentTicks.Count >= _maxReappliesPerWindow)
        {
            _cooldownUntilTick = nowTickMs + _cooldownMs;
            _recentTicks.Clear();
            return false;
        }

        _recentTicks.Enqueue(nowTickMs);
        return true;
    }

    public void Reset()
    {
        _recentTicks.Clear();
        _cooldownUntilTick = 0;
    }
}
