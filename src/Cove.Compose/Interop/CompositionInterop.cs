using System.Runtime.InteropServices;
using Windows.System;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.System.Com;
using Windows.Win32.System.WinRT;
using Windows.Win32.System.WinRT.Composition;
using WinRT;

namespace Cove.Compose.Interop;

/// <summary>
/// Thin WinRT/COM interop bridge between Windows.UI.Composition and Direct2D WARP / Win32 HWNDs.
/// Uses raw COM vtable dispatch + CsWinRT MarshalInspectable.FromAbi so WinRT return values never
/// hit legacy System.__ComObject marshaling under .NET 8.
/// </summary>
internal static unsafe partial class CompositionInterop
{
    private static readonly Guid IidCompositorDesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");
    private static readonly Guid IidCompositorInterop = new("25297D5C-3AD4-4C9C-B5CF-E36A38512330");
    private static readonly Guid IidDrawingSurfaceInterop = typeof(ICompositionDrawingSurfaceInterop).GUID;
    private static readonly Guid IidGraphicsDeviceInterop = typeof(ICompositionGraphicsDeviceInterop).GUID;

    [StructLayout(LayoutKind.Sequential)]
    private struct RawDispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [LibraryImport("CoreMessaging.dll")]
    private static partial int CreateDispatcherQueueController(RawDispatcherQueueOptions options, out nint dispatcherQueueController);

    public static DispatcherQueueController CreateDispatcherQueueOnCurrentThread()
    {
        var options = new RawDispatcherQueueOptions
        {
            dwSize = sizeof(RawDispatcherQueueOptions),
            threadType = 2,    // DQTYPE_THREAD_CURRENT
            apartmentType = 2  // DQTAT_COM_STA
        };

        int hr = CreateDispatcherQueueController(options, out nint controllerAbi);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInspectable<DispatcherQueueController>.FromAbi(controllerAbi);
        }
        finally
        {
            if (controllerAbi != 0)
                ((IUnknown*)controllerAbi)->Release();
        }
    }

    public static DesktopWindowTarget CreateDesktopWindowTarget(Compositor compositor, nint hwnd, bool isTopmost)
    {
        nint compAbi = MarshalInspectable<Compositor>.FromManaged(compositor);
        try
        {
            var iid = IidCompositorDesktopInterop;
            HRESULT hr = ((IUnknown*)compAbi)->QueryInterface(in iid, out void* desktopInterop);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositorDesktopInterop)");

            try
            {
                // ICompositorDesktopInterop slot 3: CreateDesktopWindowTarget(HWND, BOOL isTopmost, IDesktopWindowTarget**)
                void** vtbl = *(void***)desktopInterop;
                var fn = (delegate* unmanaged[Stdcall]<void*, nint, int, nint*, int>)vtbl[3];
                nint targetAbi = 0;
                int hrCall = fn(desktopInterop, hwnd, isTopmost ? 1 : 0, &targetAbi);
                Marshal.ThrowExceptionForHR(hrCall);
                try
                {
                    return MarshalInspectable<DesktopWindowTarget>.FromAbi(targetAbi);
                }
                finally
                {
                    if (targetAbi != 0)
                        ((IUnknown*)targetAbi)->Release();
                }
            }
            finally
            {
                ((IUnknown*)desktopInterop)->Release();
            }
        }
        finally
        {
            if (compAbi != 0)
                ((IUnknown*)compAbi)->Release();
        }
    }

    public static CompositionGraphicsDevice CreateGraphicsDevice(Compositor compositor, ID2D1Device* d2dDevice)
    {
        nint compAbi = MarshalInspectable<Compositor>.FromManaged(compositor);
        try
        {
            var iid = IidCompositorInterop;
            HRESULT hr = ((IUnknown*)compAbi)->QueryInterface(in iid, out void* compInterop);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositorInterop)");

            try
            {
                // ICompositorInterop slot 5: CreateGraphicsDevice(IUnknown* renderingDevice, ICompositionGraphicsDevice**)
                void** vtbl = *(void***)compInterop;
                var fn = (delegate* unmanaged[Stdcall]<void*, void*, nint*, int>)vtbl[5];
                nint gdAbi = 0;
                int hrCall = fn(compInterop, d2dDevice, &gdAbi);
                Marshal.ThrowExceptionForHR(hrCall);
                try
                {
                    return MarshalInspectable<CompositionGraphicsDevice>.FromAbi(gdAbi);
                }
                finally
                {
                    if (gdAbi != 0)
                        ((IUnknown*)gdAbi)->Release();
                }
            }
            finally
            {
                ((IUnknown*)compInterop)->Release();
            }
        }
        finally
        {
            if (compAbi != 0)
                ((IUnknown*)compAbi)->Release();
        }
    }

    public static void SetRenderingDevice(CompositionGraphicsDevice graphicsDevice, ID2D1Device* d2dDevice)
    {
        nint gdAbi = MarshalInspectable<CompositionGraphicsDevice>.FromManaged(graphicsDevice);
        try
        {
            var iid = IidGraphicsDeviceInterop;
            HRESULT hr = ((IUnknown*)gdAbi)->QueryInterface(in iid, out void* gdInteropVoid);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositionGraphicsDeviceInterop)");

            var gdInterop = (ICompositionGraphicsDeviceInterop*)gdInteropVoid;
            try
            {
                gdInterop->SetRenderingDevice((IUnknown*)d2dDevice);
            }
            finally
            {
                gdInterop->Release();
            }
        }
        finally
        {
            if (gdAbi != 0)
                ((IUnknown*)gdAbi)->Release();
        }
    }

    public static ID2D1DeviceContext* BeginDraw(
        CompositionDrawingSurface surface,
        out System.Drawing.Point updateOffset)
    {
        nint surfaceAbi = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            var iid = IidDrawingSurfaceInterop;
            HRESULT hr = ((IUnknown*)surfaceAbi)->QueryInterface(in iid, out void* interopVoid);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositionDrawingSurfaceInterop)");

            var interop = (ICompositionDrawingSurfaceInterop*)interopVoid;
            try
            {
                Guid iidDc = typeof(ID2D1DeviceContext).GUID;
                interop->BeginDraw(null, in iidDc, out void* dcVoid, out System.Drawing.Point offset);
                updateOffset = offset;
                return (ID2D1DeviceContext*)dcVoid;
            }
            finally
            {
                interop->Release();
            }
        }
        finally
        {
            if (surfaceAbi != 0)
                ((IUnknown*)surfaceAbi)->Release();
        }
    }

    public static void EndDraw(CompositionDrawingSurface surface)
    {
        nint surfaceAbi = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            var iid = IidDrawingSurfaceInterop;
            HRESULT hr = ((IUnknown*)surfaceAbi)->QueryInterface(in iid, out void* interopVoid);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositionDrawingSurfaceInterop)");

            var interop = (ICompositionDrawingSurfaceInterop*)interopVoid;
            try
            {
                interop->EndDraw();
            }
            finally
            {
                interop->Release();
            }
        }
        finally
        {
            if (surfaceAbi != 0)
                ((IUnknown*)surfaceAbi)->Release();
        }
    }

    public static void ResizeSurface(CompositionDrawingSurface surface, int widthPx, int heightPx)
    {
        nint surfaceAbi = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            var iid = IidDrawingSurfaceInterop;
            HRESULT hr = ((IUnknown*)surfaceAbi)->QueryInterface(in iid, out void* interopVoid);
            NativeHelpers.ThrowIfFailed(hr, "QueryInterface(ICompositionDrawingSurfaceInterop)");

            var interop = (ICompositionDrawingSurfaceInterop*)interopVoid;
            try
            {
                interop->Resize(new System.Drawing.Size(Math.Max(1, widthPx), Math.Max(1, heightPx)));
            }
            finally
            {
                interop->Release();
            }
        }
        finally
        {
            if (surfaceAbi != 0)
                ((IUnknown*)surfaceAbi)->Release();
        }
    }
}
