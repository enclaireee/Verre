namespace Cove.Core.Contracts;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Alt = 1 << 0,
    Control = 1 << 1,
    Shift = 1 << 2,
    Win = 1 << 3
}

/// <summary>
/// Platform-agnostic key chord representation using Win32 virtual key codes.
/// </summary>
public readonly record struct HotkeyChord(KeyModifiers Modifiers, uint VirtualKey)
{
    public static bool TryParse(string? text, out HotkeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        KeyModifiers mods = KeyModifiers.None;
        uint vk = 0;

        foreach (string rawPart in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string part = rawPart.ToLowerInvariant();
            switch (part)
            {
                case "alt":
                    mods |= KeyModifiers.Alt;
                    break;
                case "ctrl":
                case "control":
                    mods |= KeyModifiers.Control;
                    break;
                case "shift":
                    mods |= KeyModifiers.Shift;
                    break;
                case "win":
                case "super":
                case "meta":
                    mods |= KeyModifiers.Win;
                    break;
                default:
                    if (!TryParseKeyToken(part, out vk))
                        return false;
                    break;
            }
        }

        if (vk == 0)
            return false;

        chord = new HotkeyChord(mods, vk);
        return true;
    }

    private static bool TryParseKeyToken(string token, out uint vk)
    {
        vk = token switch
        {
            "space" => 0x20,
            "tab" => 0x09,
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "backtick" or "`" or "oem3" or "tilde" => 0xC0,
            "delete" or "del" => 0x2E,
            "backspace" => 0x08,
            _ => 0
        };

        if (vk != 0) return true;

        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }

        if (token.StartsWith('f') && int.TryParse(token[1..], out int fNum) && fNum is >= 1 and <= 24)
        {
            vk = (uint)(0x6F + fNum);
            return true;
        }

        return false;
    }

    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        parts.Add(FormatKey(VirtualKey));
        return string.Join("+", parts);
    }

    private static string FormatKey(uint vk) => vk switch
    {
        0x20 => "Space",
        0x09 => "Tab",
        0x0D => "Enter",
        0x1B => "Esc",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0xC0 => "`",
        >= 'A' and <= 'Z' => ((char)vk).ToString(),
        >= '0' and <= '9' => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        _ => $"0x{vk:X2}"
    };
}

public enum SwitcherAction
{
    Next,
    Previous,
    SameAppNext,
    SameAppPrevious,
    ToggleScope,
    CloseSelected,
    MinimizeSelected,
    MoveToWorkspace,
    JumpToIndex,
    FilterAppendChar,
    FilterBackspace,
    FilterClear,
    Commit,
    Cancel
}

public sealed record SwitcherKeyEventArgs(
    SwitcherAction Action,
    int WorkspaceNumber = 0,
    char TypedChar = '\0');

public interface IGlobalInputService : IDisposable
{
    event EventHandler<string>? HotkeyTriggered;
    event EventHandler<SwitcherKeyEventArgs>? SwitcherInput;
    event EventHandler<bool>? CapsLockChanged;

    bool IsSwitcherSessionActive { get; set; }

    /// <summary>
    /// Optional lock-free predicate invoked on bare Escape key-down to dismiss an open Cove modal
    /// overlay (e.g. Spotlight) even if Win32 foreground focus was blocked by an elevated window or IME.
    /// Must never block the hook thread.
    /// </summary>
    Func<bool>? EscapeInterceptor { get; set; }

    void Start();
    void ReloadBindings(Config.ShellSettings settings);
}
