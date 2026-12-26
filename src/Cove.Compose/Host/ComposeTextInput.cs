using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Theme;

namespace Cove.Compose.Host;

/// <summary>
/// Pure Direct2D/DirectWrite single-line text input primitive (zero Win32 EDIT chrome leaks).
/// Supports caret movement, Shift selection, Ctrl+A/C/V/X/Backspace, Home/End, placeholder text,
/// and zero-CPU caret blinking (timer only active while focused).
/// </summary>
public sealed class ComposeTextInput
{
    private string _text = string.Empty;
    private int _caret;
    private int _selectionAnchor;
    private bool _focused;
    private bool _caretVisible = true;

    public string Text
    {
        get => _text;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_text, next, StringComparison.Ordinal)) return;
            _text = next;
            _caret = _selectionAnchor = _text.Length;
            TextChanged?.Invoke(_text);
        }
    }

    public string Placeholder { get; set; } = string.Empty;
    public int CaretIndex => _caret;
    public bool IsFocused => _focused;
    public bool CaretVisible => _focused && _caretVisible;
    public bool HasSelection => _caret != _selectionAnchor;

    public event Action<string>? TextChanged;
    public Func<string?>? ReadClipboardText { get; set; }
    public Action<string>? WriteClipboardText { get; set; }

    public void SetFocused(bool focused)
    {
        _focused = focused;
        _caretVisible = focused;
    }

    public void ToggleCaretBlink() => _caretVisible = !_caretVisible;

    public void Clear()
    {
        _text = string.Empty;
        _caret = 0;
        _selectionAnchor = 0;
        _caretVisible = true;
        TextChanged?.Invoke(_text);
    }

    public void SelectAll()
    {
        _selectionAnchor = 0;
        _caret = _text.Length;
        _caretVisible = true;
    }

    public bool HandleChar(char ch)
    {
        if (!_focused) return false;
        // Ignore control chars (handled by HandleKeyDown)
        if (ch < 0x20 || ch == 0x7F)
            return false;

        InsertString(ch.ToString());
        return true;
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (!_focused) return false;
        _caretVisible = true;

        if (e.Ctrl && !e.Alt)
        {
            switch (e.VirtualKey)
            {
                case 'A':
                    SelectAll();
                    return true;
                case 'C':
                    if (HasSelection)
                        WriteClipboardText?.Invoke(GetSelectedText());
                    return true;
                case 'X':
                    if (HasSelection)
                    {
                        WriteClipboardText?.Invoke(GetSelectedText());
                        DeleteSelection();
                    }
                    return true;
                case 'V':
                {
                    string? clip = ReadClipboardText?.Invoke();
                    if (!string.IsNullOrEmpty(clip))
                    {
                        string singleLine = clip.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
                        InsertString(singleLine);
                    }
                    return true;
                }
                case 0x08: // Ctrl+Backspace (delete previous word)
                    DeletePreviousWord();
                    return true;
            }
        }

        switch (e.VirtualKey)
        {
            case 0x25: // Left
                MoveCaret(-1, e.Shift, e.Ctrl);
                return true;
            case 0x27: // Right
                MoveCaret(+1, e.Shift, e.Ctrl);
                return true;
            case 0x24: // Home
                _caret = 0;
                if (!e.Shift) _selectionAnchor = _caret;
                return true;
            case 0x23: // End
                _caret = _text.Length;
                if (!e.Shift) _selectionAnchor = _caret;
                return true;
            case 0x08: // Backspace
                if (HasSelection)
                {
                    DeleteSelection();
                }
                else if (_caret > 0)
                {
                    _text = _text.Remove(_caret - 1, 1);
                    _caret--;
                    _selectionAnchor = _caret;
                    TextChanged?.Invoke(_text);
                }
                return true;
            case 0x2E: // Delete
                if (HasSelection)
                {
                    DeleteSelection();
                }
                else if (_caret < _text.Length)
                {
                    _text = _text.Remove(_caret, 1);
                    TextChanged?.Invoke(_text);
                }
                return true;
        }

        return false;
    }

    public void Render(
        Canvas2D canvas,
        RectF bounds,
        CoveThemePalette palette,
        float fontSize = 15f,
        TextFontRole role = TextFontRole.Display,
        TextWeight weight = TextWeight.Regular,
        RgbaColor? overrideTextColor = null,
        RgbaColor? overrideCaretColor = null)
    {
        RgbaColor textColor = overrideTextColor ?? palette.TextPrimary;
        RgbaColor caretColor = overrideCaretColor ?? palette.Accent;

        if (string.IsNullOrEmpty(_text))
        {
            if (!string.IsNullOrEmpty(Placeholder))
            {
                canvas.DrawText(Placeholder, bounds, palette.TextMuted.ScaleAlpha(0.72), fontSize, role, weight);
            }
            if (CaretVisible)
            {
                float ch = MathF.Min(bounds.Height - 4f, fontSize * 1.25f);
                float cy = bounds.Top + (bounds.Height - ch) * 0.5f;
                canvas.FillRoundedRect(new RectF(bounds.Left, cy, 1.8f, ch), 0.9f, caretColor);
            }
            return;
        }

        // Measure caret X and horizontal scroll offset if text exceeds bounds
        float caretOffsetX = _caret > 0
            ? canvas.MeasureText(_text[.._caret], fontSize, role, weight).Width
            : 0f;
        float scrollX = MathF.Max(0f, caretOffsetX - (bounds.Width - 6f));

        canvas.PushRectClip(bounds);
        try
        {
            if (HasSelection)
            {
                int s0 = Math.Min(_caret, _selectionAnchor);
                int s1 = Math.Max(_caret, _selectionAnchor);
                float x0 = s0 > 0 ? canvas.MeasureText(_text[..s0], fontSize, role, weight).Width : 0f;
                float x1 = canvas.MeasureText(_text[..s1], fontSize, role, weight).Width;
                float sh = MathF.Min(bounds.Height - 4f, fontSize * 1.32f);
                float sy = bounds.Top + (bounds.Height - sh) * 0.5f;
                canvas.FillRoundedRect(new RectF(bounds.Left + x0 - scrollX, sy, MathF.Max(2f, x1 - x0), sh), 3f, palette.AccentSoftFill);
            }

            var textRect = new RectF(bounds.Left - scrollX, bounds.Top, MathF.Max(bounds.Width + scrollX + 64f, bounds.Width), bounds.Height);
            canvas.DrawText(_text, textRect, textColor, fontSize, role, weight, ellipsis: false);

            if (CaretVisible)
            {
                float ch = MathF.Min(bounds.Height - 4f, fontSize * 1.25f);
                float cy = bounds.Top + (bounds.Height - ch) * 0.5f;
                float cx = bounds.Left + caretOffsetX - scrollX;
                canvas.FillRoundedRect(new RectF(cx, cy, 1.8f, ch), 0.9f, caretColor);
            }
        }
        finally
        {
            canvas.PopRectClip();
        }
    }

    private string GetSelectedText()
    {
        int s0 = Math.Min(_caret, _selectionAnchor);
        int s1 = Math.Max(_caret, _selectionAnchor);
        return _text[s0..s1];
    }

    private void InsertString(string s)
    {
        int s0 = Math.Min(_caret, _selectionAnchor);
        int s1 = Math.Max(_caret, _selectionAnchor);
        _text = string.Concat(_text.AsSpan(0, s0), s, _text.AsSpan(s1));
        _caret = _selectionAnchor = s0 + s.Length;
        _caretVisible = true;
        TextChanged?.Invoke(_text);
    }

    private void DeleteSelection()
    {
        int s0 = Math.Min(_caret, _selectionAnchor);
        int s1 = Math.Max(_caret, _selectionAnchor);
        if (s1 <= s0) return;
        _text = _text.Remove(s0, s1 - s0);
        _caret = _selectionAnchor = s0;
        TextChanged?.Invoke(_text);
    }

    private void DeletePreviousWord()
    {
        if (HasSelection)
        {
            DeleteSelection();
            return;
        }
        if (_caret == 0) return;
        int idx = _caret - 1;
        while (idx > 0 && char.IsWhiteSpace(_text[idx])) idx--;
        while (idx > 0 && !char.IsWhiteSpace(_text[idx - 1])) idx--;
        _text = _text.Remove(idx, _caret - idx);
        _caret = _selectionAnchor = idx;
        TextChanged?.Invoke(_text);
    }

    private void MoveCaret(int dir, bool extendSelection, bool byWord)
    {
        if (!extendSelection && HasSelection)
        {
            _caret = dir < 0 ? Math.Min(_caret, _selectionAnchor) : Math.Max(_caret, _selectionAnchor);
            _selectionAnchor = _caret;
            return;
        }

        if (byWord)
        {
            int idx = _caret;
            if (dir < 0)
            {
                while (idx > 0 && char.IsWhiteSpace(_text[idx - 1])) idx--;
                while (idx > 0 && !char.IsWhiteSpace(_text[idx - 1])) idx--;
            }
            else
            {
                while (idx < _text.Length && !char.IsWhiteSpace(_text[idx])) idx++;
                while (idx < _text.Length && char.IsWhiteSpace(_text[idx])) idx++;
            }
            _caret = idx;
        }
        else
        {
            _caret = Math.Clamp(_caret + dir, 0, _text.Length);
        }

        if (!extendSelection)
            _selectionAnchor = _caret;
    }
}
