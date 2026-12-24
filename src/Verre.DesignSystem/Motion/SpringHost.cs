using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Verre.Core.Physics;

namespace Verre.DesignSystem.Motion;

/// <summary>
/// Central 120Hz+ interruptible damped-spring driver tied to WPF CompositionTarget.Rendering.
/// Automatically unsubscribes when all springs settle so resting CPU usage is 0%.
/// </summary>
public sealed class SpringHost : IDisposable
{
    private readonly List<SpringBinding> _bindings = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTimestampSeconds;
    private bool _isAttached;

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
        if (IsReducedMotionActive)
        {
            spring.SnapTo(target);
            onUpdate(target);
            onCompleted?.Invoke();
            return new SpringHandle(this, spring);
        }

        spring.SetTarget(target, config);

        var existing = _bindings.FirstOrDefault(b => ReferenceEquals(b.Spring, spring));
        if (existing is not null)
        {
            existing.OnUpdate = onUpdate;
            existing.OnCompleted = onCompleted;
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
        _bindings.RemoveAll(b => ReferenceEquals(b.Spring, spring));
        if (_bindings.Count == 0)
            Detach();
    }

    private void EnsureAttached()
    {
        if (_isAttached) return;
        _lastTimestampSeconds = _clock.Elapsed.TotalSeconds;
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
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTimestampSeconds;
        _lastTimestampSeconds = now;

        if (dt <= 0) return;

        for (int i = _bindings.Count - 1; i >= 0; i--)
        {
            var binding = _bindings[i];
            double val = binding.Spring.Step(dt);
            binding.OnUpdate(val);

            if (binding.Spring.IsSettled)
            {
                _bindings.RemoveAt(i);
                binding.OnCompleted?.Invoke();
            }
        }

        if (_bindings.Count == 0)
            Detach();
    }

    public void Dispose()
    {
        _bindings.Clear();
        Detach();
    }

    private sealed class SpringBinding(DampedSpring spring, Action<double> onUpdate, Action? onCompleted)
    {
        public DampedSpring Spring { get; } = spring;
        public Action<double> OnUpdate { get; set; } = onUpdate;
        public Action? OnCompleted { get; set; } = onCompleted;
    }

    public readonly struct SpringHandle(SpringHost host, DampedSpring spring)
    {
        public void Cancel() => host.Cancel(spring);
    }
}
