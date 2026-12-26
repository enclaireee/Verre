using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cove.Core.Theme;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.System.Com;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Cove.Compose.Interop;

internal static unsafe class NativeHelpers
{
    public static readonly HWND HwndTop = new((void*)0);
    public static readonly HWND HwndTopmost = new((void*)-1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ThrowIfFailed(HRESULT hr, string context)
    {
        if (hr.Failed)
            Marshal.ThrowExceptionForHR(hr.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SafeRelease<T>(ref T* ptr) where T : unmanaged
    {
        if (ptr != null)
        {
            ((IUnknown*)ptr)->Release();
            ptr = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static D2D1_COLOR_F ToD2D(this RgbaColor c) => new()
    {
        r = c.Rf,
        g = c.Gf,
        b = c.Bf,
        a = c.Af
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static D2D_MATRIX_3X2_F ToD2DMatrix(this Matrix3x2 m) =>
        Unsafe.BitCast<Matrix3x2, D2D_MATRIX_3X2_F>(m);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Matrix3x2 ToMatrix3x2(this D2D_MATRIX_3X2_F d) =>
        Unsafe.BitCast<D2D_MATRIX_3X2_F, Matrix3x2>(d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Windows.UI.Color ToWinUiColor(this RgbaColor c) =>
        Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B);

    public static bool IsClientAreaAnimationEnabled()
    {
        BOOL enabled = true;
        if (PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETCLIENTAREAANIMATION, 0, &enabled, 0))
            return enabled != 0;
        return true;
    }

    public static bool IsKeyDown(int vk) => (PInvoke.GetKeyState(vk) & 0x8000) != 0;

    public static string? TryReadClipboardUnicodeText()
    {
        const uint CF_UNICODETEXT = 13;
        if (!PInvoke.OpenClipboard(HWND.Null))
            return null;
        try
        {
            HANDLE hData = PInvoke.GetClipboardData(CF_UNICODETEXT);
            if (hData.IsNull) return null;
            void* ptr = PInvoke.GlobalLock(new HGLOBAL(hData.Value));
            if (ptr == null) return null;
            try
            {
                return Marshal.PtrToStringUni((nint)ptr);
            }
            finally
            {
                PInvoke.GlobalUnlock(new HGLOBAL(hData.Value));
            }
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    public static nint LoadSystemCursor(Core.Compose.HitCursor cursor)
    {
        PCWSTR id = cursor switch
        {
            Core.Compose.HitCursor.Hand => PInvoke.IDC_HAND,
            Core.Compose.HitCursor.IBeam => PInvoke.IDC_IBEAM,
            Core.Compose.HitCursor.SizeWE => PInvoke.IDC_SIZEWE,
            Core.Compose.HitCursor.SizeAll => PInvoke.IDC_SIZEALL,
            _ => PInvoke.IDC_ARROW
        };
        return (nint)PInvoke.LoadCursor(HINSTANCE.Null, id).Value;
    }
}
