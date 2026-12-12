using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ScreenObserver.Core.Interop;

/// <summary>
/// WGC activation + interop helpers (Windows.Graphics.Capture from a desktop app).
/// Allows monitor capture item creation and WinRT IDirect3DDevice bridging.
/// </summary>
internal static class WgcInterop
{
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34FCC");

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode, EntryPoint = "WindowsCreateString", ExactSpelling = true)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll", EntryPoint = "WindowsDeleteString", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", EntryPoint = "RoGetActivationFactory", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    public static bool IsWgcSupported()
    {
        try
        {
            return Windows.Foundation.Metadata.ApiInformation.IsApiContractPresent(
                "Windows.Foundation.UniversalApiContract", 8) ||
                IsGraphicsCaptureVersionPresent();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsGraphicsCaptureVersionPresent()
    {
        try
        {
            return Windows.Foundation.Metadata.ApiInformation.IsTypePresent(
                "Windows.Graphics.Capture.GraphicsCaptureItem");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Create the capture item for a monitor. Throws on failure.</summary>
    public static GraphicsCaptureItem CreateItemForMonitor(nint hMonitor)
    {
        var iidItem = IID_IGraphicsCaptureItem;
        var factory = GetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem");
        try
        {
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory);
            var itemAbi = interop.CreateForMonitor(hMonitor, ref iidItem);
            return GraphicsCaptureItem.FromAbi(itemAbi)!;
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    /// <summary>Bridge an ID3D11Device to a WinRT IDirect3DDevice.</summary>
    public static IDirect3DDevice CreateDirect3DDeviceFromD3d11(nint d3d11Device)
    {
        var hr = NativeMethods.CreateDirect3D11DeviceFromDXGIDevice(d3d11Device, out var inspectablePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
        }
        finally
        {
            Marshal.Release(inspectablePtr);
        }
    }

    /// <summary>Extract the native ID3D11Texture2D from an IDirect3DSurface. Caller owns the returned reference.</summary>
    public static nint TextureFromSurface(object surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var iid = IID_ID3D11Texture2D;
        return access.GetInterface(ref iid);
    }

    private static nint GetActivationFactory(string runtimeClassName)
    {
        var hr = WindowsCreateString(runtimeClassName, runtimeClassName.Length, out var hstring);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var iid = IID_IUnknown;
            hr = RoGetActivationFactory(hstring, ref iid, out var factory);
            Marshal.ThrowExceptionForHR(hr);
            return factory;
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }
}
