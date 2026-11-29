namespace LingCat.LiveKit.Media;

public enum PackedPixelFormat { Bgra, Rgba }

public readonly record struct VideoFrameInfo(int Width, int Height, int Stride, PackedPixelFormat Format,
    int RotationDegrees, long TimestampUs);

// The SDK has already copied the native frame into this managed array. Retain it without another copy.
public sealed class VideoFrameBuffer : IDisposable
{
    private Action? _release;
    public VideoFrameBuffer(VideoFrameInfo info, ReadOnlyMemory<byte> pixels)
    {
        if (info.Width <= 0 || info.Height <= 0 || info.Stride < (long)info.Width * 4 ||
            pixels.Length < (long)info.Stride * info.Height || info.RotationDegrees is not (0 or 90 or 180 or 270))
            throw new ArgumentException("Invalid packed video frame layout.", nameof(info));
        Info = info;
        Pixels = pixels;
    }

    public VideoFrameInfo Info { get; }
    public ReadOnlyMemory<byte> Pixels { get; }

    public static VideoFrameBuffer CopyPooled(VideoFrameInfo info, ReadOnlySpan<byte> pixels)
    {
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var buffer = pool.Rent(pixels.Length);
        try
        {
            pixels.CopyTo(buffer);
            return new VideoFrameBuffer(info, buffer.AsMemory(0, pixels.Length)) { _release = () => pool.Return(buffer) };
        }
        catch { pool.Return(buffer); throw; }
    }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

public sealed class VideoFrameQueue
{
    private VideoFrameBuffer? _latest;
    private long _received, _dropped;
    public long Received => Interlocked.Read(ref _received);
    public long Dropped => Interlocked.Read(ref _dropped);
    public event Action? FrameAvailable;

    public void Publish(VideoFrameBuffer frame)
    {
        Interlocked.Increment(ref _received);
        if (Interlocked.Exchange(ref _latest, frame) is { } old)
        {
            Interlocked.Increment(ref _dropped);
            old.Dispose();
        }
        FrameAvailable?.Invoke();
    }

    public VideoFrameBuffer? TakeLatest() => Interlocked.Exchange(ref _latest, null);
}
