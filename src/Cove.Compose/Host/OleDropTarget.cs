using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;
using Windows.Win32.UI.Shell;

namespace Cove.Compose.Host;

/// <summary>
/// Zero-WPF COM IDropTarget built with .NET 8 ComWrappers for dragging files from Explorer
/// directly into the Center Cove File Drop Shelf over CoveInputHost.
/// </summary>
internal sealed unsafe class OleDropTarget : IDisposable
{
    private const ushort CfHdrop = 15;
    private const uint TymedHglobal = 1;

    private readonly HWND _hwnd;
    private readonly Func<int, int, bool> _onDragCheck;
    private readonly Action<string[], int, int> _onDrop;
    private readonly Action _onLeave;
    private nint _ccwPtr;
    private bool _registered;
    private bool _disposed;

    public OleDropTarget(
        nint hwnd,
        Func<int, int, bool> onDragCheck,
        Action<string[], int, int> onDrop,
        Action onLeave)
    {
        _hwnd = new HWND((void*)hwnd);
        _onDragCheck = onDragCheck;
        _onDrop = onDrop;
        _onLeave = onLeave;
    }

    public void Register()
    {
        if (_registered || _disposed || _hwnd.IsNull) return;
        _ccwPtr = DropTargetWrappers.Instance.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
        HRESULT hr = PInvoke.RegisterDragDrop(_hwnd, (IDropTarget*)_ccwPtr);
        if (hr.Succeeded)
            _registered = true;
        else
            ReleaseCcw();
    }

    private bool HandleDragCheck(POINTL pt, uint* pdwEffect)
    {
        var clientPt = new System.Drawing.Point(pt.x, pt.y);
        PInvoke.ScreenToClient(_hwnd, ref clientPt);
        bool ok = _onDragCheck(clientPt.X, clientPt.Y);
        *pdwEffect = ok ? (uint)DROPEFFECT.DROPEFFECT_COPY : (uint)DROPEFFECT.DROPEFFECT_NONE;
        return ok;
    }

    private void HandleDrop(IDataObject* pDataObj, POINTL pt, uint* pdwEffect)
    {
        var clientPt = new System.Drawing.Point(pt.x, pt.y);
        PInvoke.ScreenToClient(_hwnd, ref clientPt);
        if (!_onDragCheck(clientPt.X, clientPt.Y) || pDataObj == null)
        {
            *pdwEffect = (uint)DROPEFFECT.DROPEFFECT_NONE;
            return;
        }

        string[] files = ExtractDroppedFiles(pDataObj);
        if (files.Length > 0)
        {
            *pdwEffect = (uint)DROPEFFECT.DROPEFFECT_COPY;
            _onDrop(files, clientPt.X, clientPt.Y);
        }
        else
        {
            *pdwEffect = (uint)DROPEFFECT.DROPEFFECT_NONE;
        }
    }

    private static string[] ExtractDroppedFiles(IDataObject* pDataObj)
    {
        var fmt = new FORMATETC
        {
            cfFormat = CfHdrop,
            ptd = null,
            dwAspect = 1u, // DVASPECT_CONTENT
            lindex = -1,
            tymed = TymedHglobal
        };

        STGMEDIUM med = default;
        try { pDataObj->GetData(in fmt, out med); }
        catch { return Array.Empty<string>(); }

        try
        {
            var hDrop = new HDROP(med.u.hGlobal.Value);
            uint count = PInvoke.DragQueryFile(hDrop, 0xFFFFFFFFu, (PWSTR)null, 0);
            if (count == 0 || count > 256)
                return Array.Empty<string>();

            var list = new List<string>((int)count);
            char* buf = stackalloc char[1024];
            for (uint i = 0; i < count; i++)
            {
                uint len = PInvoke.DragQueryFile(hDrop, i, new PWSTR(buf), 1024);
                if (len > 0)
                    list.Add(new string(buf, 0, (int)len));
            }
            return list.ToArray();
        }
        finally
        {
            PInvoke.ReleaseStgMedium(&med);
        }
    }

    private void ReleaseCcw()
    {
        if (_ccwPtr != 0)
        {
            ((IUnknown*)_ccwPtr)->Release();
            _ccwPtr = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_registered && !_hwnd.IsNull)
        {
            PInvoke.RevokeDragDrop(_hwnd);
            _registered = false;
        }
        ReleaseCcw();
    }

    private sealed class DropTargetWrappers : ComWrappers
    {
        public static DropTargetWrappers Instance { get; } = new();

        private static readonly Guid IidDropTarget = typeof(IDropTarget).GUID;
        private static readonly ComInterfaceEntry* Entries;

        static DropTargetWrappers()
        {
            GetIUnknownImpl(out nint fpQi, out nint fpAddRef, out nint fpRelease);
            nint* vtbl = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DropTargetWrappers), sizeof(nint) * 7);
            vtbl[0] = fpQi;
            vtbl[1] = fpAddRef;
            vtbl[2] = fpRelease;
            vtbl[3] = (nint)(delegate* unmanaged<nint, IDataObject*, uint, POINTL, uint*, int>)&DragEnter;
            vtbl[4] = (nint)(delegate* unmanaged<nint, uint, POINTL, uint*, int>)&DragOver;
            vtbl[5] = (nint)(delegate* unmanaged<nint, int>)&DragLeave;
            vtbl[6] = (nint)(delegate* unmanaged<nint, IDataObject*, uint, POINTL, uint*, int>)&Drop;

            Entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DropTargetWrappers), sizeof(ComInterfaceEntry));
            Entries[0] = new ComInterfaceEntry { IID = IidDropTarget, Vtable = (nint)vtbl };
        }

        protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
        {
            if (obj is OleDropTarget)
            {
                count = 1;
                return Entries;
            }
            count = 0;
            return null;
        }

        protected override object? CreateObject(nint externalComObject, CreateObjectFlags flags) => null;
        protected override void ReleaseObjects(IEnumerable objects) { }

        [UnmanagedCallersOnly]
        private static int DragEnter(nint thisPtr, IDataObject* pDataObj, uint grfKeyState, POINTL pt, uint* pdwEffect)
        {
            try
            {
                var target = ComInterfaceDispatch.GetInstance<OleDropTarget>((ComInterfaceDispatch*)thisPtr);
                target.HandleDragCheck(pt, pdwEffect);
                return 0;
            }
            catch (Exception ex) { return ex.HResult; }
        }

        [UnmanagedCallersOnly]
        private static int DragOver(nint thisPtr, uint grfKeyState, POINTL pt, uint* pdwEffect)
        {
            try
            {
                var target = ComInterfaceDispatch.GetInstance<OleDropTarget>((ComInterfaceDispatch*)thisPtr);
                target.HandleDragCheck(pt, pdwEffect);
                return 0;
            }
            catch (Exception ex) { return ex.HResult; }
        }

        [UnmanagedCallersOnly]
        private static int DragLeave(nint thisPtr)
        {
            try
            {
                var target = ComInterfaceDispatch.GetInstance<OleDropTarget>((ComInterfaceDispatch*)thisPtr);
                target._onLeave();
                return 0;
            }
            catch (Exception ex) { return ex.HResult; }
        }

        [UnmanagedCallersOnly]
        private static int Drop(nint thisPtr, IDataObject* pDataObj, uint grfKeyState, POINTL pt, uint* pdwEffect)
        {
            try
            {
                var target = ComInterfaceDispatch.GetInstance<OleDropTarget>((ComInterfaceDispatch*)thisPtr);
                target.HandleDrop(pDataObj, pt, pdwEffect);
                return 0;
            }
            catch (Exception ex) { return ex.HResult; }
        }
    }
}
