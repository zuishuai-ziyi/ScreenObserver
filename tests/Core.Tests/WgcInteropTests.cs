using System.Reflection;
using System.Runtime.InteropServices;
using ScreenObserver.Core.Capture;
using ScreenObserver.Core.Interop;
using Vortice.Direct3D11;
using Xunit;
using WinRT;
using D3D11 = ScreenObserver.Core.Capture.D3D11Helper;

namespace Core.Tests;

public class WgcInteropTests
{
    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11SurfaceFromDXGISurface", ExactSpelling = true)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(nint dxgiSurface, out nint inspectable);

    /// <summary>
    /// Regression for v1.0.0: WgcInterop.IID_ID3D11Texture2D had a typo (…34FCC instead of
    /// …34F9C), so every real WGC frame crashed the capture loop with InvalidCastException
    /// ("Specified cast is not valid"). The GUID must stay in sync with ID3D11Texture2D.
    /// </summary>
    [Fact]
    public void IID_ID3D11Texture2D_MatchesComInterfaceGuid()
    {
        var field = typeof(WgcInterop).GetField("IID_ID3D11Texture2D",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        Assert.Equal(typeof(ID3D11Texture2D).GUID, (Guid)field!.GetValue(null)!);
    }

    /// <summary>
    /// Full interop path without needing a live capture session: create a texture, wrap it
    /// as a WinRT IDirect3DSurface, and let TextureFromSurface unwrap it. On v1.0.0 code
    /// this throws InvalidCastException.
    /// </summary>
    [Fact]
    public void TextureFromSurface_RetrievesTexture_FromWrappedTexture()
    {
        using var device = D3D11.CreateDevice();
        Assert.NotNull(device);

        var desc = new Texture2DDescription
        {
            Width = 64,
            Height = 64,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
            BindFlags = BindFlags.RenderTarget,
        };
        using var texture = device.CreateTexture2D(desc);

        var iidDxgiSurface = typeof(Vortice.DXGI.IDXGISurface).GUID;
        var hrSurface = Marshal.QueryInterface(texture.NativePointer, ref iidDxgiSurface, out var dxgiSurface);
        Assert.Equal(0, hrSurface);
        try
        {
            var hrWrap = CreateDirect3D11SurfaceFromDXGISurface(dxgiSurface, out var inspectable);
            Assert.Equal(0, hrWrap);
            Assert.NotEqual(nint.Zero, inspectable);
            try
            {
                var surface = MarshalInterface<Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface>.FromAbi(inspectable);
                var texPtr = WgcInterop.TextureFromSurface(surface);
                Assert.NotEqual(nint.Zero, texPtr);
                using var unwrapped = new ID3D11Texture2D(texPtr);
                var got = unwrapped.Description;
                Assert.Equal(64u, got.Width);
                Assert.Equal(64u, got.Height);
                Assert.Equal(Vortice.DXGI.Format.B8G8R8A8_UNorm, got.Format);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }
        finally
        {
            Marshal.Release(dxgiSurface);
        }
    }
}
