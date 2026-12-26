namespace Cove.Core.Contracts;

public sealed record AiUsageWindow(
    string Label,
    double UsedPercent,
    double RemainingPercent,
    string? DetailValue,
    DateTimeOffset? ResetsAtUtc,
    int? WindowMinutes,
    string? PaceSummary,
    bool IsOverPace);

public sealed record AiUsageAccount(
    string Name,
    string Provider,
    IReadOnlyList<AiUsageWindow> Windows,
    DateTimeOffset UpdatedAtUtc)
{
    public double LowestRemainingPercent =>
        Windows.Count == 0 ? 100.0 : Windows.Min(w => w.RemainingPercent);
}

/// <summary>
/// Read-only local AI plan-limit aggregator (Claude Code, Codex, T3 Code, or custom JSON/URL).
/// Runs strictly opt-in (0% CPU and zero network traffic when disabled).
/// </summary>
public interface IAiUsageService : IDisposable
{
    string LocalDropDirectory { get; }
    IReadOnlyList<AiUsageAccount> Accounts { get; }
    event EventHandler? Updated;

    Task RefreshAsync(CancellationToken ct = default);
}
