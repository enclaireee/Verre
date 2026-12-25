using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Cove.Core.Physics;

namespace Cove.DesignSystem.Motion;

/// <summary>
/// Central VSync-aligned interruptible damped-spring driver tied to WPF CompositionTarget.Rendering.
/// Uses RenderingEventArgs.RenderingTime for jitter-free frame pacing, avoids per-frame LINQ allocations,
/// and automatically unsubscribes when all springs settle so resting CPU usage is 0%.
/// </summary>
public sealed class SpringHost : IDisposable
{
    private readonly List<SpringBinding> _bindings = new();
    private readonly List<SpringBinding> _tickSnapshot = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastRenderTime = TimeSpan.Zero;
    private double _lastWallSeconds;
    private bool _isAttached;
    private bool _disposed;

    public bool RespectReduceMotion { get; set; } = true;

    public bool IsReducedMotionActive =>
        RespectReduceMotion && !SystemParameters.ClientAreaAnimation;

    public SpringHandle Animate(
        DampedSpring spring,
        double target,
        Action<double> onUpdate,
        SpringConfig? config = null,
        Action? onCompleted = null)
    {
        if (_disposed || !double.IsFinite(target))
            return new SpringHandle(this, spring);

        if (IsReducedMotionActive)
        {
            Cancel(spring);
            spring.SnapTo(target);
            onUpdate(target);
            onCompleted?.Invoke();
            return new SpringHandle(this, spring);
        }

        spring.SetTarget(target, config);

        if (spring.IsSettled)
        {
            Cancel(spring);
            spring.SnapTo(target);
            onUpdate(target);
            onCompleted?.Invoke();
            return new SpringHandle(this, spring);
        }

        // Zero-allocation linear scan (usually < 16 active springs)
        SpringBinding? existing = null;
        for (int i = 0; i < _bindings.Count; i++)
        {
            if (ReferenceEquals(_bindings[i].Spring, spring))
            {
                existing = _bindings[i];
                break;
            }
        }

        if (existing is not null)
        {
            existing.OnUpdate = onUpdate;
            existing.OnCompleted = onCompleted;
            existing.Cancelled = false;
            existing.Generation++;
        }
        else
        {
            _bindings.Add(new SpringBinding(spring, onUpdate, onCompleted));
        }

        EnsureAttached();
        return new SpringHandle(this, spring);
    }

    public void Cancel(DampedSpring spring)
    {
        for (int i = _bindings.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_bindings[i].Spring, spring))
            {
                _bindings[i].Cancelled = true;
                _bindings.RemoveAt(i);
                break;
            }
        }

        if (_bindings.Count == 0)
            Detach();
    }

    private void EnsureAttached()
    {
        if (_isAttached || _disposed) return;
        _lastRenderTime = TimeSpan.Zero;
        _lastWallSeconds = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnRenderTick;
        _isAttached = true;
    }

    private void Detach()
    {
        if (!_isAttached) return;
        CompositionTarget.Rendering -= OnRenderTick;
        _isAttached = false;
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            Detach();
            return;
        }

        double dt;
        if (e is RenderingEventArgs re && re.RenderingTime > TimeSpan.Zero)
        {
            if (_lastRenderTime > TimeSpan.Zero && re.RenderingTime <= _lastRenderTime)
                return; // WPF can invoke Rendering twice for the same VSync timestamp

            dt = _lastRenderTime > TimeSpan.Zero
                ? (re.RenderingTime - _lastRenderTime).TotalSeconds
                : (_clock.Elapsed.TotalSeconds - _lastWallSeconds);
            _lastRenderTime = re.RenderingTime;
            _lastWallSeconds = _clock.Elapsed.TotalSeconds;
        }
        else
        {
            double now = _clock.Elapsed.TotalSeconds;
            dt = now - _lastWallSeconds;
            _lastWallSeconds = now;
        }

        if (dt <= 0.0005) return;
        if (dt > 0.04) dt = 1.0 / 60.0; // Prevent post-stall teleport jump

        // Snapshot into a reusable buffer so re-entrant Animate()/Cancel() calls inside
        // OnUpdate or OnCompleted can never corrupt iteration or throw ArgumentOutOfRangeException.
        _tickSnapshot.Clear();
        for (int i = 0; i < _bindings.Count; i++)
            _tickSnapshot.Add(_bindings[i]);

        try
        {
            for (int i = 0; i < _tickSnapshot.Count; i++)
            {
                if (_disposed) break;

                var binding = _tickSnapshot[i];
                if (binding.Cancelled) continue;

                int genBefore = binding.Generation;
                double val = binding.Spring.Step(dt);

                binding.OnUpdate(val);

                // Only settle/remove if callback did not cancel or retarget this spring
                if (!binding.Cancelled && binding.Generation == genBefore && binding.Spring.IsSettled)
                {
                    _bindings.Remove(binding);
                    binding.OnCompleted?.Invoke();
                }
            }
        }
        finally
        {
            _tickSnapshot.Clear();
            if (_disposed || _bindings.Count == 0)
                Detach();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        for (int i = 0; i < _bindings.Count; i++)
            _bindings[i].Cancelled = true;
        _bindings.Clear();
        _tickSnapshot.Clear();
        Detach();
    }

    private sealed class SpringBinding(DampedSpring spring, Action<double> onUpdate, Action? onCompleted)
    {
        public DampedSpring Spring { get; } = spring;
        public Action<double> OnUpdate { get; set; } = onUpdate;
        public Action? OnCompleted { get; set; } = onCompleted;
        public bool Cancelled { get; set; }
        public int Generation { get; set; }
    }

    public readonly struct SpringHandle(SpringHost host, DampedSpring spring)
    {
        public void Cancel() => host.Cancel(spring);
    }
}
