using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenObserver.Core.Capture;

/// <summary>Shared D3D11 helpers for the DDA and WGC backends.</summary>
internal static class D3D11Helper
{
    public static ID3D11Device CreateDevice()
    {
        var levels = new[]
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1,
            FeatureLevel.Level_10_0,
        };

        ID3D11Device? device = null;
        try
        {
            device = D3D11.D3D11CreateDevice(
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                levels);
            return device;
        }
        catch
        {
            device?.Dispose();
        }

        // WARP software rasterizer — keeps DDA usable on odd GPUs
        return D3D11.D3D11CreateDevice(
            DriverType.Software,
            DeviceCreationFlags.BgraSupport,
            levels);
    }

    public static ID3D11Texture2D CreateStaging(ID3D11Device device, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        return device.CreateTexture2D(desc);
    }

    /// <summary>
    /// Copy a GPU texture (assumed B8G8R8A8) into a managed BGRA buffer, applying desktop rotation.
    /// dest must be (destWidth*destHeight*4) bytes.
    /// </summary>
    public static unsafe void ReadTextureRotated(
        ID3D11Device device,
        ID3D11Texture2D source,
        ModeRotation rotation,
        int srcWidth,
        int srcHeight,
        byte[] dest,
        int destWidth,
        int destHeight)
    {
        var ctx = device.ImmediateContext;
        using var staging = CreateStaging(device, srcWidth, srcHeight);
        ctx.CopyResource(staging, source);

        var mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var srcPtr = (byte*)mapped.DataPointer;
            var srcStride = (int)mapped.RowPitch;
            fixed (byte* dst = dest)
            {
                switch (rotation)
                {
                    case ModeRotation.Unspecified:
                    case ModeRotation.Identity:
                        CopyRows(srcPtr, srcStride, dst, destWidth * 4, destHeight);
                        break;
                    case ModeRotation.Rotate90:
                        // source is stored landscape; 90° rotation: dst(x,y) = src(y, srcH-1-x)
                        for (var y = 0; y < destHeight; y++)
                        {
                            var dstRow = dst + (long)y * destWidth * 4;
                            var sx = srcHeight - 1 - y;
                            for (var x = 0; x < destWidth; x++)
                            {
                                var sy = x;
                                var srcPx = srcPtr + (long)sy * srcStride + (long)sx * 4;
                                var dstPx = dstRow + (long)x * 4;
                                *(uint*)dstPx = *(uint*)srcPx;
                            }
                        }
                        break;
                    case ModeRotation.Rotate180:
                        for (var y = 0; y < destHeight; y++)
                        {
                            var dstRow = dst + (long)y * destWidth * 4;
                            var sy = destHeight - 1 - y;
                            for (var x = 0; x < destWidth; x++)
                            {
                                var sx = destWidth - 1 - x;
                                var srcPx = srcPtr + (long)sy * srcStride + (long)sx * 4;
                                var dstPx = dstRow + (long)x * 4;
                                *(uint*)dstPx = *(uint*)srcPx;
                            }
                        }
                        break;
                    case ModeRotation.Rotate270:
                        // dst(x,y) = src(srcW-1-y, x)
                        for (var y = 0; y < destHeight; y++)
                        {
                            var dstRow = dst + (long)y * destWidth * 4;
                            var sx = y;
                            for (var x = 0; x < destWidth; x++)
                            {
                                var sy = srcWidth - 1 - x;
                                var srcPx = srcPtr + (long)sy * srcStride + (long)sx * 4;
                                var dstPx = dstRow + (long)x * 4;
                                *(uint*)dstPx = *(uint*)srcPx;
                            }
                        }
                        break;
                    default:
                        CopyRows(srcPtr, srcStride, dst, destWidth * 4, destHeight);
                        break;
                }
            }
        }
        finally
        {
            ctx.Unmap(staging, 0);
        }
    }

    private static unsafe void CopyRows(byte* src, int srcStride, byte* dst, int dstStride, int height)
    {
        for (var y = 0; y < height; y++)
        {
            Buffer.MemoryCopy(src + (long)y * srcStride, dst + (long)y * dstStride, dstStride, dstStride);
        }
    }

    /// <summary>Copy the top-left sub-rect of a texture (identity rotation) into a managed BGRA buffer.</summary>
    public static unsafe void ReadTextureSubRect(
        ID3D11Device device,
        ID3D11Texture2D source,
        byte[] dest,
        int copyWidth,
        int copyHeight,
        int destWidth)
    {
        var ctx = device.ImmediateContext;
        var desc = source.Description;
        using var staging = CreateStaging(device, (int)desc.Width, (int)desc.Height);
        ctx.CopyResource(staging, source);
        var mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var srcPtr = (byte*)mapped.DataPointer;
            var srcStride = (int)mapped.RowPitch;
            var rowBytes = copyWidth * 4;
            fixed (byte* dst = dest)
            {
                for (var y = 0; y < copyHeight; y++)
                {
                    Buffer.MemoryCopy(srcPtr + (long)y * srcStride, dst + (long)y * destWidth * 4, rowBytes, rowBytes);
                }
            }
        }
        finally
        {
            ctx.Unmap(staging, 0);
        }
    }
}
