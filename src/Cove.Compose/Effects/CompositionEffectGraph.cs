using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cove.Core.Theme;
using Windows.Foundation;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.Win32.System.Com;
using WinRT;

namespace Cove.Compose.Effects;

public enum GraphicsEffectPropertyMapping : int
{
    Unknown = 0,
    Direct = 1,
    VectorX = 2,
    VectorY = 3,
    VectorZ = 4,
    VectorW = 5,
    RectToVector4 = 6,
    RadiansToDegrees = 7,
    ColorMatrixAlphaMode = 8,
    ColorToVector3 = 9,
    ColorToVector4 = 10
}

/// <summary>
/// Pure zero-Win2D Direct2D effect descriptor exposing IGraphicsEffect + IGraphicsEffectSource +
/// IGraphicsEffectD2D1Interop via .NET 8 ComWrappers so Windows.UI.Composition.Compositor.CreateEffectFactory
/// runs GPU Gaussian blur, adaptive tint, and micro-grain tiling directly inside dwm.exe
/// without loading Win2D, WinAppSDK, D3D9, or hardware GPU drivers in Cove.exe.
/// </summary>
public abstract class D2DEffectNode
{
    public string Name { get; set; } = string.Empty;
    public abstract Guid EffectId { get; }
    public abstract uint PropertyCount { get; }
    public abstract uint SourceCount { get; }

    public virtual bool TryGetNamedPropertyMapping(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
    {
        index = 0;
        mapping = GraphicsEffectPropertyMapping.Unknown;
        return false;
    }

    public abstract object? GetPropertyValue(uint index);
    public abstract object? GetSource(uint index);
}

public sealed class GaussianBlurNode : D2DEffectNode
{
    // CLSID_D2D1GaussianBlur
    private static readonly Guid Clsid = new("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5");

    public object? Source { get; set; }
    public float BlurAmount { get; set; } = 24f;
    public uint Optimization { get; set; } = 1; // D2D1_GAUSSIANBLUR_OPTIMIZATION_BALANCED
    public uint BorderMode { get; set; } = 1;   // D2D1_BORDER_MODE_HARD (prevents edge bleed!)

    public override Guid EffectId => Clsid;
    public override uint PropertyCount => 3;
    public override uint SourceCount => 1;

    public override bool TryGetNamedPropertyMapping(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
    {
        if (string.Equals(name, "BlurAmount", StringComparison.Ordinal))
        {
            index = 0;
            mapping = GraphicsEffectPropertyMapping.Direct;
            return true;
        }
        return base.TryGetNamedPropertyMapping(name, out index, out mapping);
    }

    public override object? GetPropertyValue(uint index) => index switch
    {
        0 => PropertyValue.CreateSingle(BlurAmount),
        1 => PropertyValue.CreateUInt32(Optimization),
        2 => PropertyValue.CreateUInt32(BorderMode),
        _ => null
    };

    public override object? GetSource(uint index) => index == 0 ? Source : null;
}

public sealed class ColorSourceNode : D2DEffectNode
{
    // CLSID_D2D1Flood
    private static readonly Guid Clsid = new("61c23c20-ae69-4d8e-94cf-50078df638f2");

    public RgbaColor Color { get; set; } = RgbaColor.FromArgb(180, 18, 18, 21);

    public override Guid EffectId => Clsid;
    public override uint PropertyCount => 1;
    public override uint SourceCount => 0;

    public override bool TryGetNamedPropertyMapping(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
    {
        if (string.Equals(name, "Color", StringComparison.Ordinal))
        {
            index = 0;
            mapping = GraphicsEffectPropertyMapping.ColorToVector4;
            return true;
        }
        return base.TryGetNamedPropertyMapping(name, out index, out mapping);
    }

    public override object? GetPropertyValue(uint index)
    {
        if (index != 0) return null;
        // D2D1_FLOOD_PROP_COLOR expects straight RGBA float[4]
        return PropertyValue.CreateSingleArray([Color.Rf, Color.Gf, Color.Bf, Color.Af]);
    }

    public override object? GetSource(uint index) => null;
}

public sealed class CompositeNode : D2DEffectNode
{
    // CLSID_D2D1Composite
    private static readonly Guid Clsid = new("48fc9f51-f6ac-48f1-8b58-3b28ac46f76d");

    public uint Mode { get; set; } = 0; // D2D1_COMPOSITE_MODE_SOURCE_OVER
    public List<object> Sources { get; } = new(2);

    public override Guid EffectId => Clsid;
    public override uint PropertyCount => 1;
    public override uint SourceCount => (uint)Sources.Count;

    public override object? GetPropertyValue(uint index) =>
        index == 0 ? PropertyValue.CreateUInt32(Mode) : null;

    public override object? GetSource(uint index) =>
        index < (uint)Sources.Count ? Sources[(int)index] : null;
}

public sealed class BlendNode : D2DEffectNode
{
    // CLSID_D2D1Blend
    private static readonly Guid Clsid = new("81c5b77b-13f8-4cdd-ad20-c890547ac65d");

    public uint Mode { get; set; } = 0; // D2D1_BLEND_MODE_MULTIPLY=0, LUMINOSITY=23, COLOR=24, OVERLAY=11
    public object? Background { get; set; }
    public object? Foreground { get; set; }

    public override Guid EffectId => Clsid;
    public override uint PropertyCount => 1;
    public override uint SourceCount => 2;

    public override object? GetPropertyValue(uint index) =>
        index == 0 ? PropertyValue.CreateUInt32(Mode) : null;

    public override object? GetSource(uint index) => index switch
    {
        0 => Background,
        1 => Foreground,
        _ => null
    };
}

public sealed class BorderNode : D2DEffectNode
{
    // CLSID_D2D1Border (tiles micro-grain texture cleanly across arbitrary sizes)
    private static readonly Guid Clsid = new("2a2d49c0-4acf-43c7-8c6a-7c4a27874d27");

    public object? Source { get; set; }
    public uint ExtendX { get; set; } = 1; // D2D1_BORDER_EDGE_MODE_WRAP
    public uint ExtendY { get; set; } = 1; // D2D1_BORDER_EDGE_MODE_WRAP

    public override Guid EffectId => Clsid;
    public override uint PropertyCount => 2;
    public override uint SourceCount => 1;

    public override object? GetPropertyValue(uint index) => index switch
    {
        0 => PropertyValue.CreateUInt32(ExtendX),
        1 => PropertyValue.CreateUInt32(ExtendY),
        _ => null
    };

    public override object? GetSource(uint index) => index == 0 ? Source : null;
}

/// <summary>
/// Custom .NET 8 ComWrappers building an exact dual WinRT+COM CCW implementing
/// IInspectable, IGraphicsEffect, IGraphicsEffectSource, and IGraphicsEffectD2D1Interop.
/// </summary>
internal sealed unsafe class EffectComWrappers : ComWrappers
{
    public static EffectComWrappers Instance { get; } = new();

    private static readonly Guid IidCompositor = new("B403CA50-7F8C-4E83-985F-CC45060036D8");
    private static readonly Guid IidInspectable = new("AF86E2E0-B12D-4c6a-9C5A-D7AA65101E90");
    private static readonly Guid IidGraphicsEffect = new("CB51C0CE-8FE6-4636-B202-861FAA07D8F3");
    private static readonly Guid IidGraphicsEffectSource = new("2D8F9DDC-4339-4EB9-9216-F9DEB75658A2");
    private static readonly Guid IidGraphicsEffectD2D1Interop = new("2FC57384-A068-44D7-A331-30982FCF7177");
    private static readonly Guid IidPropertyValue = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");

    private static readonly ComInterfaceEntry* Entries;
    private static readonly int EntryCount;

    static EffectComWrappers()
    {
        GetIUnknownImpl(out nint fpQueryInterface, out nint fpAddRef, out nint fpRelease);

        // IInspectable / IGraphicsEffectSource vtable (6 slots)
        nint* inspVtbl = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 6);
        inspVtbl[0] = fpQueryInterface;
        inspVtbl[1] = fpAddRef;
        inspVtbl[2] = fpRelease;
        inspVtbl[3] = (nint)(delegate* unmanaged<nint, uint*, Guid**, int>)&GetIids;
        inspVtbl[4] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetRuntimeClassName;
        inspVtbl[5] = (nint)(delegate* unmanaged<nint, int*, int>)&GetTrustLevel;

        // IGraphicsEffect vtable (8 slots: IInspectable + get_Name + put_Name)
        nint* effVtbl = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 8);
        for (int i = 0; i < 6; i++) effVtbl[i] = inspVtbl[i];
        effVtbl[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetName;
        effVtbl[7] = (nint)(delegate* unmanaged<nint, nint, int>)&PutName;

        // IGraphicsEffectD2D1Interop vtable (9 slots: IUnknown + 6 methods)
        nint* interopVtbl = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(nint) * 9);
        interopVtbl[0] = fpQueryInterface;
        interopVtbl[1] = fpAddRef;
        interopVtbl[2] = fpRelease;
        interopVtbl[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&GetEffectId;
        interopVtbl[4] = (nint)(delegate* unmanaged<nint, char*, uint*, GraphicsEffectPropertyMapping*, int>)&GetNamedPropertyMapping;
        interopVtbl[5] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetPropertyCount;
        interopVtbl[6] = (nint)(delegate* unmanaged<nint, uint, nint*, int>)&GetProperty;
        interopVtbl[7] = (nint)(delegate* unmanaged<nint, uint, nint*, int>)&GetSource;
        interopVtbl[8] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetSourceCount;

        EntryCount = 4;
        Entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(EffectComWrappers), sizeof(ComInterfaceEntry) * EntryCount);
        Entries[0] = new ComInterfaceEntry { IID = IidGraphicsEffect, Vtable = (nint)effVtbl };
        Entries[1] = new ComInterfaceEntry { IID = IidGraphicsEffectSource, Vtable = (nint)inspVtbl };
        Entries[2] = new ComInterfaceEntry { IID = IidGraphicsEffectD2D1Interop, Vtable = (nint)interopVtbl };
        Entries[3] = new ComInterfaceEntry { IID = IidInspectable, Vtable = (nint)inspVtbl };
    }

    public static CompositionEffectFactory CreateEffectFactory(
        Compositor compositor,
        D2DEffectNode node,
        IEnumerable<string>? animatableProperties = null)
    {
        nint unk = Instance.GetOrCreateComInterfaceForObject(node, CreateComInterfaceFlags.None);
        try
        {
            var iidEff = IidGraphicsEffect;
            int hrEff = ((IUnknown*)unk)->QueryInterface(in iidEff, out void* effPtr);
            Marshal.ThrowExceptionForHR(hrEff);
            try
            {
                nint compAbi = MarshalInspectable<Compositor>.FromManaged(compositor);
                try
                {
                    var iidComp = IidCompositor;
                    int hrComp = ((IUnknown*)compAbi)->QueryInterface(in iidComp, out void* icomp);
                    Marshal.ThrowExceptionForHR(hrComp);
                    try
                    {
                        void** vtbl = *(void***)icomp;
                        nint factoryAbi = 0;

                        if (animatableProperties is null)
                        {
                            // ICompositor slot 11: CreateEffectFactory(IGraphicsEffect*, ICompositionEffectFactory**)
                            var fn = (delegate* unmanaged[Stdcall]<void*, void*, nint*, int>)vtbl[11];
                            int hrCall = fn(icomp, effPtr, &factoryAbi);
                            Marshal.ThrowExceptionForHR(hrCall);
                        }
                        else
                        {
                            // ICompositor slot 12: CreateEffectFactoryWithProperties(IGraphicsEffect*, IIterable<HSTRING>*, ICompositionEffectFactory**)
                            nint propsAbi = MarshalInterface<IEnumerable<string>>.FromManaged(animatableProperties);
                            try
                            {
                                var fn = (delegate* unmanaged[Stdcall]<void*, void*, nint, nint*, int>)vtbl[12];
                                int hrCall = fn(icomp, effPtr, propsAbi, &factoryAbi);
                                Marshal.ThrowExceptionForHR(hrCall);
                            }
                            finally
                            {
                                if (propsAbi != 0)
                                    ((IUnknown*)propsAbi)->Release();
                            }
                        }

                        try
                        {
                            return MarshalInspectable<CompositionEffectFactory>.FromAbi(factoryAbi);
                        }
                        finally
                        {
                            if (factoryAbi != 0)
                                ((IUnknown*)factoryAbi)->Release();
                        }
                    }
                    finally
                    {
                        ((IUnknown*)icomp)->Release();
                    }
                }
                finally
                {
                    if (compAbi != 0)
                        ((IUnknown*)compAbi)->Release();
                }
            }
            finally
            {
                ((IUnknown*)effPtr)->Release();
            }
        }
        finally
        {
            ((IUnknown*)unk)->Release();
        }
    }

    protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
    {
        if (obj is D2DEffectNode)
        {
            count = EntryCount;
            return Entries;
        }
        count = 0;
        return null;
    }

    protected override object? CreateObject(nint externalComObject, CreateObjectFlags flags) => null;
    protected override void ReleaseObjects(IEnumerable objects) { }

    // --- IInspectable ---
    [UnmanagedCallersOnly]
    private static int GetIids(nint thisPtr, uint* iidCount, Guid** iids)
    {
        *iidCount = 0;
        *iids = null;
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int GetRuntimeClassName(nint thisPtr, nint* className)
    {
        *className = MarshalString.FromManaged("Cove.Compose.Effects.D2DEffectNode");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int GetTrustLevel(nint thisPtr, int* trustLevel)
    {
        *trustLevel = 0; // BaseTrust
        return 0;
    }

    // --- IGraphicsEffect ---
    [UnmanagedCallersOnly]
    private static int GetName(nint thisPtr, nint* name)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            *name = MarshalString.FromManaged(node.Name ?? string.Empty);
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int PutName(nint thisPtr, nint name)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            node.Name = MarshalString.FromAbi(name);
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    // --- IGraphicsEffectD2D1Interop ---
    [UnmanagedCallersOnly]
    private static int GetEffectId(nint thisPtr, Guid* id)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            *id = node.EffectId;
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int GetNamedPropertyMapping(nint thisPtr, char* name, uint* index, GraphicsEffectPropertyMapping* mapping)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            string propName = Marshal.PtrToStringUni((nint)name) ?? string.Empty;
            if (node.TryGetNamedPropertyMapping(propName, out uint idx, out var map))
            {
                *index = idx;
                *mapping = map;
                return 0;
            }
            *index = 0;
            *mapping = GraphicsEffectPropertyMapping.Unknown;
            return unchecked((int)0x80070057); // E_INVALIDARG
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertyCount(nint thisPtr, uint* count)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            *count = node.PropertyCount;
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int GetProperty(nint thisPtr, uint index, nint* value)
    {
        *value = 0;
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            object? pv = node.GetPropertyValue(index);
            if (pv is null)
                return unchecked((int)0x80070057);

            nint inspAbi = MarshalInspectable<object>.FromManaged(pv);
            try
            {
                var iid = IidPropertyValue;
                int hr = ((IUnknown*)inspAbi)->QueryInterface(in iid, out void* pvPtr);
                if (hr < 0) return hr;
                *value = (nint)pvPtr;
                return 0;
            }
            finally
            {
                ((IUnknown*)inspAbi)->Release();
            }
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int GetSource(nint thisPtr, uint index, nint* source)
    {
        *source = 0;
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            object? src = node.GetSource(index);
            if (src is null)
                return unchecked((int)0x80070057);

            if (src is D2DEffectNode childNode)
            {
                nint childUnk = Instance.GetOrCreateComInterfaceForObject(childNode, CreateComInterfaceFlags.None);
                try
                {
                    var iid = IidGraphicsEffectSource;
                    int hr = ((IUnknown*)childUnk)->QueryInterface(in iid, out void* srcPtr);
                    if (hr < 0) return hr;
                    *source = (nint)srcPtr;
                    return 0;
                }
                finally
                {
                    ((IUnknown*)childUnk)->Release();
                }
            }

            if (src is IGraphicsEffectSource winrtSource)
            {
                *source = MarshalInterface<IGraphicsEffectSource>.FromManaged(winrtSource);
                return 0;
            }

            return unchecked((int)0x80004002); // E_NOINTERFACE
        }
        catch (Exception ex) { return ex.HResult; }
    }

    [UnmanagedCallersOnly]
    private static int GetSourceCount(nint thisPtr, uint* count)
    {
        try
        {
            var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
            *count = node.SourceCount;
            return 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }
}

/// <summary>
/// Builds GPU-accelerated DWM CompositionEffectBrushes for Cove Indirect Glass:
/// - Host acrylic (blurs desktop/apps behind HWND via CreateHostBackdropBrush)
/// - Nested glass (blurs panels behind menus/tooltips inside the same tree via CreateBackdropBrush)
/// Both run entirely inside dwm.exe with zero hardware GPU device in Cove.exe.
/// </summary>
public sealed class GlassEffectFactory : IDisposable
{
    private readonly Compositor _compositor;
    private readonly CompositionEffectFactory _acrylicFactory;
    private readonly CompositionEffectFactory _acrylicNoiseFactory;
    private CompositionSurfaceBrush? _noiseBrush;
    private bool _disposed;

    public GlassEffectFactory(Compositor compositor)
    {
        _compositor = compositor;
        _acrylicFactory = BuildAcrylicFactory(includeNoise: false);
        _acrylicNoiseFactory = BuildAcrylicFactory(includeNoise: true);
    }

    public void SetMicroGrainNoiseBrush(CompositionSurfaceBrush? noiseBrush) =>
        _noiseBrush = noiseBrush;

    private CompositionEffectFactory BuildAcrylicFactory(bool includeNoise)
    {
        var blur = new GaussianBlurNode
        {
            Name = "Blur",
            Source = new CompositionEffectSourceParameter("Backdrop"),
            BlurAmount = 24f,
            BorderMode = 1 // Hard border: zero edge halo
        };

        var tint = new ColorSourceNode
        {
            Name = "Tint",
            Color = RgbaColor.FromArgb(196, 18, 18, 21)
        };

        // Composite tint over blurred backdrop
        var composite = new CompositeNode
        {
            Name = "TintComposite",
            Mode = 0 // SOURCE_OVER
        };
        composite.Sources.Add(blur);
        composite.Sources.Add(tint);

        D2DEffectNode root = composite;
        if (includeNoise)
        {
            var tiledNoise = new BorderNode
            {
                Name = "NoiseTile",
                Source = new CompositionEffectSourceParameter("Noise"),
                ExtendX = 1, // Wrap
                ExtendY = 1  // Wrap
            };
            var finalComposite = new CompositeNode
            {
                Name = "NoiseComposite",
                Mode = 0 // SOURCE_OVER
            };
            finalComposite.Sources.Add(composite);
            finalComposite.Sources.Add(tiledNoise);
            root = finalComposite;
        }

        return EffectComWrappers.CreateEffectFactory(_compositor, root, ["Blur.BlurAmount", "Tint.Color"]);
    }

    /// <summary>
    /// Creates an acrylic brush sampling live desktop/windows behind the visual host (HostBackdropBrush).
    /// </summary>
    public CompositionEffectBrush CreateHostGlassBrush(RgbaColor tint, float blurAmount = 24f, bool withNoise = false)
    {
        bool useNoise = withNoise && _noiseBrush is not null;
        var brush = (useNoise ? _acrylicNoiseFactory : _acrylicFactory).CreateBrush();
        brush.SetSourceParameter("Backdrop", _compositor.CreateHostBackdropBrush());
        if (useNoise && _noiseBrush is not null)
            brush.SetSourceParameter("Noise", _noiseBrush);
        UpdateBrush(brush, tint, blurAmount);
        return brush;
    }

    /// <summary>
    /// Creates a nested glass brush sampling underlying Cove panels inside the same visual tree
    /// (CreateBackdropBrush) for context menus, tooltips, and Spotlight Action Panels over glass.
    /// </summary>
    public CompositionEffectBrush CreateNestedGlassBrush(RgbaColor tint, float blurAmount = 18f)
    {
        var brush = _acrylicFactory.CreateBrush();
        brush.SetSourceParameter("Backdrop", _compositor.CreateBackdropBrush());
        UpdateBrush(brush, tint, blurAmount);
        return brush;
    }

    public static void UpdateBrush(CompositionEffectBrush brush, RgbaColor tint, float blurAmount)
    {
        brush.Properties.InsertScalar("Blur.BlurAmount", Math.Clamp(blurAmount, 0f, 60f));
        brush.Properties.InsertColor("Tint.Color", Windows.UI.Color.FromArgb(tint.A, tint.R, tint.G, tint.B));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _acrylicFactory.Dispose();
        _acrylicNoiseFactory.Dispose();
    }
}
