using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Skia.Controls;
using LingCat.LiveKit.Media;
using SkiaSharp;

namespace LingCat.LiveKit.MewUI;

public enum VideoFit { Contain, Cover, Fill }

public sealed class VideoView : SkiaCanvasView
{
    private readonly IDispatcher _dispatcher;
    private readonly SkiaVideoRenderer _renderer = new();
    private VideoFrameQueue? _queue;
    private VideoFrameBuffer? _frame;
    private int _posted;
    private volatile bool _disposed;
    public VideoFit Fit { get; set; }
    public bool Mirror { get; set; }
    public long Presented { get; private set; }
    public VideoFrameInfo? LastPresentedFrame { get; private set; }
    public double LastRenderMs { get; private set; }
    public event Action<VideoFrameInfo>? FramePainted;

    public VideoView(IDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        ContinuousAnimation = false;
        PaintSurface += Paint;
    }

    public bool Bind(VideoFrameQueue? queue)
    {
        if (ReferenceEquals(queue, _queue)) return false;
        if (_queue is not null) _queue.FrameAvailable -= RequestPaint;
        _queue = queue;
        _frame?.Dispose();
        _frame = null;
        LastPresentedFrame = null;
        if (queue is not null) queue.FrameAvailable += RequestPaint;
        InvalidateVisual();
        return true;
    }

    private void RequestPaint()
    {
        if (_disposed || Interlocked.Exchange(ref _posted, 1) != 0) return;
        _dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (!_disposed) InvalidateVisual();
        });
    }

    private void Paint(SKCanvas canvas, SKImageInfo area)
    {
        canvas.Clear(new SKColor(22, 25, 26));
        var next = _queue?.TakeLatest();
        if (next is not null)
        {
            _frame?.Dispose();
            _frame = next;
        }
        if (_frame is null) return;
        var started = Stopwatch.GetTimestamp();
        if (!_renderer.Draw(canvas, area, _frame, Fit, Mirror)) return;
        LastRenderMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (next is not null) { Presented++; LastPresentedFrame = next.Info; FramePainted?.Invoke(next.Info); }
    }

    protected override void OnDispose()
    {
        _disposed = true;
        if (_queue is not null) _queue.FrameAvailable -= RequestPaint;
        _queue = null;
        _frame?.Dispose();
        _frame = null;
        PaintSurface -= Paint;
        _renderer.Dispose();
        base.OnDispose();
    }
}

internal sealed class SkiaVideoRenderer : IDisposable
{
    private readonly SKBitmap _bitmap = new();

    public unsafe bool Draw(SKCanvas canvas, SKImageInfo area, VideoFrameBuffer frame, VideoFit fit, bool mirror)
    {
        var f = frame.Info;
        var info = new SKImageInfo(f.Width, f.Height, f.Format == PackedPixelFormat.Bgra ? SKColorType.Bgra8888 : SKColorType.Rgba8888,
            SKAlphaType.Opaque);
        float width = f.RotationDegrees is 90 or 270 ? f.Height : f.Width;
        float height = f.RotationDegrees is 90 or 270 ? f.Width : f.Height;
        float sx = area.Width / width, sy = area.Height / height;
        if (fit != VideoFit.Fill) sx = sy = fit == VideoFit.Cover ? Math.Max(sx, sy) : Math.Min(sx, sy);

        // This demo uses SkiaCanvasView's synchronous raster path, with no GPU interop provider.
        // Reset the bitmap before unpinning; no native object may retain the borrowed pointer.
        fixed (byte* pixels = frame.Pixels.Span)
        {
            if (!_bitmap.InstallPixels(info, (nint)pixels, f.Stride)) return false;
            canvas.Save();
            try
            {
                canvas.ClipRect(new SKRect(0, 0, area.Width, area.Height));
                canvas.Translate(area.Width / 2f, area.Height / 2f);
                canvas.Scale(mirror ? -sx : sx, sy);
                canvas.RotateDegrees(f.RotationDegrees);
                canvas.DrawBitmap(_bitmap, -f.Width / 2f, -f.Height / 2f);
            }
            finally { canvas.Restore(); _bitmap.Reset(); }
        }
        return true;
    }

    public void Dispose() => _bitmap.Dispose();
}
