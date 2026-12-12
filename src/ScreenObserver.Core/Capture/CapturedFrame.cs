using System.Buffers;
using System.Diagnostics;

namespace ScreenObserver.Core.Capture;

/// <summary>Query-performance-counter helpers shared by all capture backends.</summary>
public static class Qpc
{
    private static readonly double InvFrequency = 1.0 / Stopwatch.Frequency;

    public static long Now() => Stopwatch.GetTimestamp();

    public static double ToMilliseconds(long qpc) => qpc * InvFrequency * 1000.0;

    public static double ElapsedMilliseconds(long startQpc) => (Now() - startQpc) * InvFrequency * 1000.0;
}

/// <summary>
/// One BGRA frame rented from the shared ArrayPool. Returned to the pool once the encoder
/// writer thread has written it (or when dropped by backpressure).
/// </summary>
public sealed class CapturedFrame
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long TimestampQpc { get; init; }

    public byte[] Pixels { get; private set; } = [];
    public int Length => Width * Height * 4;

    private int _rentedLength; // >0 while outstanding; guards double return

    internal static CapturedFrame Rent(int width, int height, long timestampQpc)
    {
        var length = width * height * 4;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        return new CapturedFrame
        {
            Width = width,
            Height = height,
            TimestampQpc = timestampQpc,
            Pixels = buffer,
            _rentedLength = length,
        };
    }

    /// <summary>Return the buffer to the pool. Idempotent.</summary>
    public void Return()
    {
        var length = Interlocked.Exchange(ref _rentedLength, 0);
        if (length > 0)
        {
            ArrayPool<byte>.Shared.Return(Pixels);
            Pixels = [];
        }
    }
}
