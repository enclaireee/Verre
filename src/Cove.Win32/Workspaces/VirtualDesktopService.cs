using Microsoft.Win32;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Workspaces;

/// <summary>
/// Reads Windows 11 Virtual Desktop count & active index cleanly from the Explorer registry
/// (build-resilient across 22H2/23H2/24H2/25H2+) and switches desktops via native Win+Ctrl shortcuts.
/// </summary>
public sealed class VirtualDesktopService : IVirtualDesktopService
{
    private const string VirtualDesktopsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

    public VirtualDesktopSnapshot GetSnapshot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(VirtualDesktopsKey);
            if (key is null)
                return new VirtualDesktopSnapshot(0, 1, false);

            byte[]? ids = key.GetValue("VirtualDesktopIDs") as byte[];
            byte[]? current = key.GetValue("CurrentVirtualDesktop") as byte[];

            if (ids is null || ids.Length < 16)
                return new VirtualDesktopSnapshot(0, 1, true);

            int count = ids.Length / 16;
            int activeIndex = 0;

            if (current is not null && current.Length == 16)
            {
                for (int i = 0; i < count; i++)
                {
                    if (ids.AsSpan(i * 16, 16).SequenceEqual(current))
                    {
                        activeIndex = i;
                        break;
                    }
                }
            }

            return new VirtualDesktopSnapshot(activeIndex, Math.Max(1, count), true);
        }
        catch
        {
            return new VirtualDesktopSnapshot(0, 1, false);
        }
    }

    private readonly object _switchSync = new();
    private CancellationTokenSource? _switchCts;

    public void SwitchToNext() =>
        Win32Interop.SendKeyChord(Win32Interop.VK_LWIN, Win32Interop.VK_LCONTROL, Win32Interop.VK_RIGHT);

    public void SwitchToPrevious() =>
        Win32Interop.SendKeyChord(Win32Interop.VK_LWIN, Win32Interop.VK_LCONTROL, Win32Interop.VK_LEFT);

    public void SwitchToIndex(int zeroBasedIndex)
    {
        var snap = GetSnapshot();
        if (zeroBasedIndex < 0 || zeroBasedIndex >= snap.DesktopCount)
            return;

        int delta = zeroBasedIndex - snap.CurrentIndex;
        if (delta == 0) return;

        int steps = Math.Abs(delta);
        bool forward = delta > 0;

        CancellationTokenSource cts;
        lock (_switchSync)
        {
            try { _switchCts?.Cancel(); } catch { }
            cts = new CancellationTokenSource();
            _switchCts = cts;
        }

        // Single step fires immediately with zero delay; multi-step runs asynchronously off the UI thread
        if (steps == 1)
        {
            if (forward) SwitchToNext();
            else SwitchToPrevious();
            cts.Dispose();
            return;
        }

        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < steps; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    if (forward) SwitchToNext();
                    else SwitchToPrevious();
                    if (i + 1 < steps)
                        await Task.Delay(35, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                cts.Dispose();
            }
        });
    }

    public void OpenTaskView() =>
        Win32Interop.SendKeyChord(Win32Interop.VK_LWIN, Win32Interop.VK_TAB);
}
