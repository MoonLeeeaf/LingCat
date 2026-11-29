using System.ComponentModel;
using System.Diagnostics;

namespace LingCat.LiveKit.Media;

public sealed record CameraSettings(string Device, string Executable = "ffmpeg", bool TestPattern = false);

// FFmpeg emits tightly packed BGRA through stdout. The caller owns and reuses the read buffer.
public sealed class CameraCapture : IAsyncDisposable
{
    public const int Width = 640, Height = 480, FramesPerSecond = 24;
    public const int BufferSize = Width * Height * 4;
    private readonly Process _process;
    private readonly Task<string> _errors;

    private CameraCapture(Process process)
    {
        _process = process;
        _errors = process.StandardError.ReadToEndAsync();
    }

    public static CameraCapture Start(CameraSettings settings)
    {
        string[] input = settings.TestPattern ? ["-re", "-f", "lavfi", "-i", $"testsrc2=size={Width}x{Height}:rate={FramesPerSecond}"] :
            OperatingSystem.IsLinux() ? ["-f", "v4l2", "-i", settings.Device] :
            OperatingSystem.IsWindows() ? ["-f", "dshow", "-i", "video=" + settings.Device] :
            OperatingSystem.IsMacOS() ? ["-f", "avfoundation", "-framerate", "30", "-i", settings.Device + ":none"] :
            throw new PlatformNotSupportedException();
        if (!settings.TestPattern && string.IsNullOrWhiteSpace(settings.Device))
            throw new ArgumentException("请输入摄像头设备名称或索引。");

        var start = new ProcessStartInfo(settings.Executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error" }.Concat(input).Concat(
            new[] { "-an", "-vf", $"scale={Width}:{Height},fps={FramesPerSecond}", "-threads", "1", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" }))
            start.ArgumentList.Add(arg);
        try { return new CameraCapture(Process.Start(start) ?? throw new IOException("无法启动摄像头采集。")); }
        catch (Win32Exception ex) { throw new IOException("无法启动 FFmpeg，请确认已安装且位于 PATH。", ex); }
    }

    public async Task ReadFrameAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.Length != BufferSize) throw new ArgumentException("Wrong camera buffer size.", nameof(buffer));
        try { await _process.StandardOutput.BaseStream.ReadExactlyAsync(buffer, token).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new IOException("摄像头采集已结束，请检查设备名称、权限及 FFmpeg 后端。", ex); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await _process.WaitForExitAsync().ConfigureAwait(false);
            await _errors.ConfigureAwait(false);
        }
        finally { _process.Dispose(); }
    }
}
