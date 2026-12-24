namespace Verre.Core.Physics;

public readonly record struct SpringConfig(double Stiffness, double Damping, double Mass = 1.0, double Precision = 0.001)
{
    /// <summary>Fluid under-damped arrival for the Living Center Notch expansion (~300ms).</summary>
    public static SpringConfig NotchOpen { get; } = new(Stiffness: 310, Damping: 26);

    /// <summary>Faster, crisp retraction so dismissal feels instantaneous (~180ms).</summary>
    public static SpringConfig NotchClose { get; } = new(Stiffness: 480, Damping: 36);

    /// <summary>Confident arrival for Control Center and Active App flyouts.</summary>
    public static SpringConfig FlyoutOpen { get; } = new(Stiffness: 360, Damping: 30);

    /// <summary>Snappy dismissal for flyouts.</summary>
    public static SpringConfig FlyoutClose { get; } = new(Stiffness: 520, Damping: 38);

    /// <summary>Tactile micro-lift for Dock icon hover magnification (silky, responsive, zero jitter).</summary>
    public static SpringConfig DockLift { get; } = new(Stiffness: 380, Damping: 29, Precision: 0.0005);

    /// <summary>Fluid macOS-style raised-cosine wave follow for Dock icon magnification & horizontal displacement.</summary>
    public static SpringConfig DockWave { get; } = new(Stiffness: 420, Damping: 34, Precision: 0.0005);

    /// <summary>Silky liquid capsule width/edge breathing synced to Dock wave and tile enter/exit.</summary>
    public static SpringConfig DockReflow { get; } = new(Stiffness: 380, Damping: 33, Precision: 0.05);

    /// <summary>Critically damped silky slide for Dock Smart Dodge hide/show.</summary>
    public static SpringConfig DockSlide { get; } = new(Stiffness: 340, Damping: 34, Precision: 0.0005);

    /// <summary>Silky liquid glide for the in-dock hover pill and tooltip (pixel coordinates).</summary>
    public static SpringConfig DockGlide { get; } = new(Stiffness: 480, Damping: 36, Precision: 0.05);

    /// <summary>Snappy entrance for Alt+Tab switcher (~140ms).</summary>
    public static SpringConfig SwitcherOpen { get; } = new(Stiffness: 520, Damping: 34);

    /// <summary>Ultra-crisp dismissal for Alt+Tab switcher (~90ms).</summary>
    public static SpringConfig SwitcherClose { get; } = new(Stiffness: 720, Damping: 42);

    /// <summary>Silky liquid selection halo glide across Alt+Tab / Spotlight / Workspace pills (pixel coordinates).</summary>
    public static SpringConfig SelectionGlide { get; } = new(Stiffness: 560, Damping: 36, Precision: 0.05);

    /// <summary>Fast confident arrival for Spotlight & Clipboard overlays.</summary>
    public static SpringConfig SpotlightOpen { get; } = new(Stiffness: 460, Damping: 34);

    /// <summary>Instantaneous retraction for Spotlight & Clipboard overlays.</summary>
    public static SpringConfig SpotlightClose { get; } = new(Stiffness: 640, Damping: 42);

    /// <summary>Fluid horizontal morph for Unified Living Center Notch OSD.</summary>
    public static SpringConfig OsdMorph { get; } = new(Stiffness: 400, Damping: 30);
}

/// <summary>
/// Interruptible 1D damped harmonic oscillator for 120Hz+ fluid UI motion.
/// Preserves momentum when Target changes mid-flight.
/// </summary>
public sealed class DampedSpring
{
    private const double MaxSubStepSeconds = 1.0 / 240.0;

    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }
    public SpringConfig Config { get; set; }

    public bool IsSettled =>
        Math.Abs(Target - Value) <= Config.Precision &&
        Math.Abs(Velocity) <= Config.Precision * 10.0;

    public DampedSpring(double initialValue, SpringConfig config)
    {
        double safe = double.IsFinite(initialValue) ? initialValue : 0.0;
        Value = safe;
        Target = safe;
        Config = config;
    }

    public void SetTarget(double target, SpringConfig? overrideConfig = null)
    {
        if (!double.IsFinite(target))
            return;
        Target = target;
        if (overrideConfig is { } cfg)
            Config = cfg;
    }

    public void SnapTo(double value)
    {
        if (!double.IsFinite(value))
            return;
        Value = value;
        Target = value;
        Velocity = 0;
    }

    public double Step(double deltaSeconds)
    {
        if (deltaSeconds <= 0 || IsSettled)
        {
            if (IsSettled)
            {
                Value = Target;
                Velocity = 0;
            }
            return Value;
        }

        // Clamp large frame stalls (e.g., wake from sleep) and sub-step for numerical stability.
        double remaining = Math.Min(deltaSeconds, 0.05);
        while (remaining > 0)
        {
            double dt = Math.Min(remaining, MaxSubStepSeconds);
            double displacement = Value - Target;
            double springForce = -Config.Stiffness * displacement;
            double dampingForce = -Config.Damping * Velocity;
            double acceleration = (springForce + dampingForce) / Math.Max(0.01, Config.Mass);

            Velocity += acceleration * dt;
            Value += Velocity * dt;
            remaining -= dt;
        }

        if (IsSettled)
        {
            Value = Target;
            Velocity = 0;
        }

        return Value;
    }
}
