using System.Runtime.InteropServices;

namespace LingCat.LiveKit.Media;

public sealed record ScreenSettings(bool TestPattern = false);

public sealed partial class ScreenCapture : IAsyncDisposable
{
    public const int Width = 1280, Height = 720, FramesPerSecond = 15;
    private readonly ScreenSettings _settings;
    private LinuxScreenPortal? _portal;
    private nint _pipeline, _sink, _bus;

    private ScreenCapture(ScreenSettings settings) => _settings = settings;

    public static ScreenCapture Start(ScreenSettings settings) => OperatingSystem.IsLinux()
        ? new(settings) : throw new PlatformNotSupportedException("此版本仅支持 Linux 桌面门户共享。");

    public Task ReadFrameAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.Length != Width * Height * 4) throw new ArgumentException("Wrong screen buffer size.", nameof(buffer));
        try
        {
            if (_pipeline == 0) Open(token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                _portal?.CheckOpen();
                var message = gst_bus_pop_filtered(_bus, 2); // GST_MESSAGE_ERROR
                if (message != 0)
                {
                    gst_message_parse_error(message, out var error, 0);
                    gst_message_unref(message);
                    throw LinuxScreenPortal.Error("屏幕采集失败", error);
                }
                var sample = gst_app_sink_try_pull_sample(_sink, 100_000_000); // 100 ms
                if (sample != 0)
                {
                    try { Copy(gst_sample_get_buffer(sample), buffer.Span); }
                    finally { gst_sample_unref(sample); }
                    return Task.CompletedTask;
                }
                if (gst_app_sink_is_eos(_sink) != 0) throw new IOException("屏幕采集已结束。");
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("缺少屏幕采集运行库，请检查 GLib/GIO 和 GStreamer 安装。", ex); }
    }

    private void Open(CancellationToken token)
    {
        if (gst_init_check(0, 0, out var error) == 0) throw LinuxScreenPortal.Error("GStreamer 初始化失败", error);
        var source = "videotestsrc is-live=true pattern=ball";
        if (!_settings.TestPattern)
        {
            var factory = gst_element_factory_find("pipewiresrc");
            if (factory == 0) throw new IOException("请安装 GStreamer PipeWire 插件（pipewiresrc）。");
            gst_object_unref(factory);
            _portal = LinuxScreenPortal.Open(token);
            source = $"pipewiresrc fd={_portal.FileDescriptor} path={_portal.Node} always-copy=true keepalive-time=200";
        }
        token.ThrowIfCancellationRequested();
        _pipeline = gst_parse_launch($"{source} ! videoconvert ! videoscale add-borders=true ! videorate " +
            $"! video/x-raw,format=BGRA,width={Width},height={Height},framerate={FramesPerSecond}/1,pixel-aspect-ratio=1/1 " +
            "! appsink name=frames max-buffers=1 drop=true sync=false", out error);
        if (_pipeline == 0 || error != 0) throw LinuxScreenPortal.Error("无法创建屏幕采集管道", error);
        _sink = gst_bin_get_by_name(_pipeline, "frames");
        _bus = gst_element_get_bus(_pipeline);
        if (_sink == 0 || _bus == 0 || gst_element_set_state(_pipeline, 4) == 0) // GST_STATE_PLAYING
            throw new IOException("无法启动屏幕采集管道。");
    }

    private static unsafe void Copy(nint buffer, Span<byte> destination)
    {
        // The appsink caps require single-plane BGRA. Honor a producer's padded stride if present.
        var meta = gst_buffer_get_video_meta(buffer);
        const int row = Width * 4, read = 1;
        GstMap map = default;
        int stride = row;
        nint data;
        if (meta != 0)
        {
            if (gst_video_meta_map(meta, 0, ref map, out data, out stride, read) == 0)
                throw new IOException("无法读取屏幕像素平面。");
        }
        else
        {
            if (gst_buffer_map(buffer, ref map, read) == 0) throw new IOException("无法读取屏幕像素缓冲区。");
            data = map.Data;
        }
        try
        {
            long offset = data - map.Data;
            if (data == 0 || offset < 0 || stride < row || (ulong)offset + (ulong)stride * (Height - 1) + row > map.Size)
                throw new IOException("屏幕像素缓冲区布局不受支持。");
            if (stride == row) new ReadOnlySpan<byte>((void*)data, destination.Length).CopyTo(destination);
            else for (int y = 0; y < Height; y++)
                new ReadOnlySpan<byte>((byte*)data + (nint)y * stride, row).CopyTo(destination.Slice(y * row, row));
        }
        finally
        {
            if (meta != 0) gst_video_meta_unmap(meta, 0, ref map);
            else gst_buffer_unmap(buffer, ref map);
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_pipeline != 0) gst_element_set_state(_pipeline, 1); // GST_STATE_NULL
            if (_bus != 0) gst_object_unref(_bus);
            if (_sink != 0) gst_object_unref(_sink);
            if (_pipeline != 0) gst_object_unref(_pipeline);
            _bus = _sink = _pipeline = 0;
        }
        finally { _portal?.Dispose(); _portal = null; }
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct GstMap
    {
        public nint Memory;
        public int Flags;
        public nint Data;
        public nuint Size, MaxSize;
        private fixed byte _reserved[8 * 8]; // two arrays of four pointers on supported 64-bit RIDs
    }

    private const string Gst = "libgstreamer-1.0.so.0", App = "libgstapp-1.0.so.0", Video = "libgstvideo-1.0.so.0";
    [LibraryImport(Gst)] private static partial int gst_init_check(nint argc, nint argv, out nint error);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] private static partial nint gst_parse_launch(string pipeline, out nint error);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] private static partial nint gst_element_factory_find(string name);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] private static partial nint gst_bin_get_by_name(nint bin, string name);
    [LibraryImport(Gst)] private static partial int gst_element_set_state(nint element, int state);
    [LibraryImport(Gst)] private static partial nint gst_element_get_bus(nint element);
    [LibraryImport(Gst)] private static partial nint gst_bus_pop_filtered(nint bus, uint types);
    [LibraryImport(Gst)] private static partial void gst_message_parse_error(nint message, out nint error, nint debug);
    [LibraryImport(Gst)] private static partial void gst_message_unref(nint message);
    [LibraryImport(Gst)] private static partial void gst_object_unref(nint obj);
    [LibraryImport(App)] private static partial int gst_app_sink_is_eos(nint sink);
    [LibraryImport(App)] private static partial nint gst_app_sink_try_pull_sample(nint sink, ulong timeout);
    [LibraryImport(Gst)] private static partial nint gst_sample_get_buffer(nint sample);
    [LibraryImport(Gst)] private static partial void gst_sample_unref(nint sample);
    [LibraryImport(Gst)] private static partial int gst_buffer_map(nint buffer, ref GstMap map, int flags);
    [LibraryImport(Gst)] private static partial void gst_buffer_unmap(nint buffer, ref GstMap map);
    [LibraryImport(Video)] private static partial nint gst_buffer_get_video_meta(nint buffer);
    [LibraryImport(Video)] private static partial int gst_video_meta_map(nint meta, uint plane, ref GstMap map, out nint data, out int stride, int flags);
    [LibraryImport(Video)] private static partial int gst_video_meta_unmap(nint meta, uint plane, ref GstMap map);
}
