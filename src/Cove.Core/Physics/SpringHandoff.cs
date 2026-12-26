namespace Cove.Core.Physics;

/// <summary>
/// Parameters mapped 1-to-1 to Windows.UI.Composition.SpringScalarNaturalMotionAnimation.
/// </summary>
public readonly record struct CompositionSpringParams(
    TimeSpan Period,
    float DampingRatio,
    float InitialValue,
    float InitialVelocity,
    float FinalValue,
    bool SnapImmediately);

/// <summary>
/// Converts Cove.Core.Physics.SpringConfig (stiffness k, damping c, mass m) to exact
/// Windows.UI.Composition SpringScalarNaturalMotionAnimation parameters (Period T, DampingRatio zeta).
/// </summary>
public static class SpringHandoff
{
    public const float MinDampingRatio = 0.001f;
    public const float MaxDampingRatio = 0.9999f;
    public const double MinPeriodSeconds = 0.001;
    public const double MaxPeriodSeconds = 10.0;

    public static (TimeSpan Period, float DampingRatio) ToNaturalMotionTuning(SpringConfig config)
    {
        double k = Math.Max(0.01, config.Stiffness);
        double m = Math.Max(0.01, config.Mass);
        double c = Math.Max(0.0, config.Damping);

        double omegaN = Math.Sqrt(k / m);
        // Verified empirically against Windows.UI.Composition SpringScalarNaturalMotionAnimation:
        // DWM treats Period as 1 / omegaN (default 50ms => omegaN = 20 rad/s), NOT 2*pi / omegaN.
        double periodSec = Math.Clamp(1.0 / omegaN, MinPeriodSeconds, MaxPeriodSeconds);

        // WinRT SpringScalarNaturalMotionAnimation requires DampingRatio in (0, 1].
        double zeta = c / (2.0 * Math.Sqrt(k * m));
        float clampedZeta = (float)Math.Clamp(zeta, MinDampingRatio, MaxDampingRatio);

        return (TimeSpan.FromSeconds(periodSec), clampedZeta);
    }

    public static CompositionSpringParams ToCompositionParams(
        SpringConfig config,
        double currentValue,
        double currentVelocity,
        double targetValue,
        bool reduceMotion = false)
    {
        float safeTarget = double.IsFinite(targetValue) ? (float)targetValue : 0f;
        float safeInitial = double.IsFinite(currentValue) ? (float)currentValue : safeTarget;
        float safeVelocity = double.IsFinite(currentVelocity) ? (float)currentVelocity : 0f;

        if (reduceMotion)
        {
            return new CompositionSpringParams(
                Period: TimeSpan.FromMilliseconds(1),
                DampingRatio: MaxDampingRatio,
                InitialValue: safeTarget,
                InitialVelocity: 0f,
                FinalValue: safeTarget,
                SnapImmediately: true);
        }

        var (period, zeta) = ToNaturalMotionTuning(config);
        return new CompositionSpringParams(
            Period: period,
            DampingRatio: zeta,
            InitialValue: safeInitial,
            InitialVelocity: safeVelocity,
            FinalValue: safeTarget,
            SnapImmediately: false);
    }
}

/// <summary>
/// Keeps an analytical shadow DampedSpring synchronized in wall-clock time alongside a
/// DWM-resident Windows.UI.Composition SpringScalarNaturalMotionAnimation so mid-flight
/// interruptions recover exact instantaneous (Value, Velocity) with zero per-frame polling.
/// </summary>
public sealed class TrackedSpring
{
    private readonly DampedSpring _spring;
    private double _lastSyncSeconds;

    public double Value => _spring.Value;
    public double Velocity => _spring.Velocity;
    public double Target => _spring.Target;
    public SpringConfig Config => _spring.Config;
    public bool IsSettled => _spring.IsSettled;

    public TrackedSpring(double initialValue, SpringConfig config, double nowSeconds = 0.0)
    {
        _spring = new DampedSpring(initialValue, config);
        _lastSyncSeconds = nowSeconds;
    }

    /// <summary>
    /// Advances the shadow integrator from the last timestamp to <paramref name="nowSeconds"/>
    /// in bounded steps so long idle spans settle accurately without frame-stall jumps.
    /// </summary>
    public (double Value, double Velocity) SampleAt(double nowSeconds)
    {
        double elapsed = nowSeconds - _lastSyncSeconds;
        if (elapsed <= 0)
            return (_spring.Value, _spring.Velocity);

        _lastSyncSeconds = nowSeconds;

        // If elapsed is long (> 3s), advance in 40ms slices until settled (DampedSpring clamps single Step to 50ms).
        double remaining = Math.Min(elapsed, 4.0);
        while (remaining > 0 && !_spring.IsSettled)
        {
            double slice = Math.Min(remaining, 0.04);
            _spring.Step(slice);
            remaining -= slice;
        }

        if (elapsed >= 4.0 && !_spring.IsSettled)
            _spring.SnapTo(_spring.Target);

        return (_spring.Value, _spring.Velocity);
    }

    public CompositionSpringParams Retarget(
        double newTarget,
        double nowSeconds,
        SpringConfig? overrideConfig = null,
        bool reduceMotion = false)
    {
        if (!double.IsFinite(newTarget))
            newTarget = _spring.Target;

        var (curVal, curVel) = SampleAt(nowSeconds);

        if (reduceMotion)
        {
            _spring.SnapTo(newTarget);
            if (overrideConfig is { } rc)
                _spring.Config = rc;
            return SpringHandoff.ToCompositionParams(_spring.Config, newTarget, 0, newTarget, reduceMotion: true);
        }

        _spring.SetTarget(newTarget, overrideConfig);
        return SpringHandoff.ToCompositionParams(_spring.Config, curVal, curVel, newTarget, reduceMotion: false);
    }

    public void SnapTo(double value, double nowSeconds)
    {
        _lastSyncSeconds = nowSeconds;
        _spring.SnapTo(value);
    }
}
