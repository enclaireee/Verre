namespace Cove.Core.Focus;

public enum FocusPhase
{
    Idle,
    Focus,
    Break
}

public sealed record FocusTimerSnapshot(
    FocusPhase Phase,
    bool IsRunning,
    TimeSpan Remaining,
    TimeSpan TotalDuration,
    int CompletedSessions)
{
    public double Progress01 => TotalDuration.TotalSeconds > 0
        ? Math.Clamp(1.0 - (Remaining.TotalSeconds / TotalDuration.TotalSeconds), 0.0, 1.0)
        : 0.0;

    public string FormattedRemaining =>
        Remaining.TotalHours >= 1
            ? $"{(int)Remaining.TotalHours}:{Remaining.Minutes:D2}:{Remaining.Seconds:D2}"
            : $"{Remaining.Minutes:D2}:{Remaining.Seconds:D2}";
}

/// <summary>
/// Pure-C# Pomodoro / Focus timer state machine for Cove's Living Center Notch.
/// </summary>
public sealed class FocusTimerEngine
{
    public TimeSpan FocusDuration { get; set; } = TimeSpan.FromMinutes(25);
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromMinutes(5);

    public FocusPhase Phase { get; private set; } = FocusPhase.Idle;
    public bool IsRunning { get; private set; }
    public TimeSpan Remaining { get; private set; } = TimeSpan.FromMinutes(25);
    public TimeSpan TotalDuration { get; private set; } = TimeSpan.FromMinutes(25);
    public int CompletedSessions { get; private set; }

    public event EventHandler<FocusPhase>? PhaseCompleted;
    public event EventHandler? StateChanged;

    public FocusTimerSnapshot Snapshot => new(Phase, IsRunning, Remaining, TotalDuration, CompletedSessions);

    public void SetPreset(int focusMinutes, int breakMinutes)
    {
        FocusDuration = TimeSpan.FromMinutes(Math.Clamp(focusMinutes, 1, 180));
        BreakDuration = TimeSpan.FromMinutes(Math.Clamp(breakMinutes, 1, 60));
        if (Phase == FocusPhase.Idle)
        {
            Remaining = FocusDuration;
            TotalDuration = FocusDuration;
        }
    }

    public void StartFocus()
    {
        Phase = FocusPhase.Focus;
        TotalDuration = FocusDuration;
        Remaining = FocusDuration;
        IsRunning = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void StartBreak()
    {
        Phase = FocusPhase.Break;
        TotalDuration = BreakDuration;
        Remaining = BreakDuration;
        IsRunning = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePause()
    {
        if (Phase == FocusPhase.Idle)
        {
            StartFocus();
            return;
        }
        IsRunning = !IsRunning;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Reset()
    {
        Phase = FocusPhase.Idle;
        IsRunning = false;
        TotalDuration = FocusDuration;
        Remaining = FocusDuration;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Tick(TimeSpan elapsed)
    {
        if (!IsRunning || Phase == FocusPhase.Idle || elapsed <= TimeSpan.Zero)
            return;

        Remaining -= elapsed;
        if (Remaining > TimeSpan.Zero)
            return;

        var finished = Phase;
        if (finished == FocusPhase.Focus)
        {
            CompletedSessions++;
            Phase = FocusPhase.Break;
            TotalDuration = BreakDuration;
            Remaining = BreakDuration;
            IsRunning = false; // Pause cleanly between sessions so user starts break intentionally
        }
        else
        {
            Phase = FocusPhase.Idle;
            TotalDuration = FocusDuration;
            Remaining = FocusDuration;
            IsRunning = false;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        PhaseCompleted?.Invoke(this, finished);
    }
}
