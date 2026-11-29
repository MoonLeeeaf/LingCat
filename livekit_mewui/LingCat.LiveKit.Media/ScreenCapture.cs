using System.ComponentModel;
using System.Diagnostics;

namespace LingCat.LiveKit.Media;

public sealed record ScreenSettings(bool TestPattern = false);

public sealed class ScreenCapture : IAsyncDisposable
{
    public const int Width = 1280, Height = 720, FramesPerSecond = 15;
    private readonly Process _process;
    private readonly Task<string> _errors;

    private ScreenCapture(Process process)
    {
        _process = process;
        _errors = process.StandardError.ReadToEndAsync();
    }

    public static ScreenCapture Start(ScreenSettings settings)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("此版本仅支持 Linux 桌面门户共享。");
        var helper = Path.Combine(AppContext.BaseDirectory, "screencast-linux.py");
        if (!File.Exists(helper)) throw new IOException("找不到 Linux 屏幕采集助手。");
        var start = new ProcessStartInfo("python3")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        start.ArgumentList.Add(helper);
        if (settings.TestPattern) start.ArgumentList.Add("--test-pattern");
        try { return new ScreenCapture(Process.Start(start) ?? throw new IOException("无法启动屏幕采集。")); }
        catch (Win32Exception ex) { throw new IOException("无法启动屏幕采集，请安装 Python 3 和 GStreamer 依赖。", ex); }
    }

    public async Task ReadFrameAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.Length != Width * Height * 4) throw new ArgumentException("Wrong screen buffer size.", nameof(buffer));
        try { await _process.StandardOutput.BaseStream.ReadExactlyAsync(buffer, token).ConfigureAwait(false); }
        catch (EndOfStreamException ex)
        {
            const string prefix = "LingCat: ";
            var error = (await _errors.WaitAsync(token).ConfigureAwait(false)).Split('\n')
                .LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
            throw new IOException(error is null ? "屏幕采集已结束，请检查桌面门户和 GStreamer 依赖。" : error[prefix.Length..].Trim(), ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Dropping the helper's private D-Bus connection revokes the portal session.
            try { if (!_process.HasExited) _process.Kill(); }
            catch (InvalidOperationException) { }
            await _process.WaitForExitAsync().ConfigureAwait(false);
            await _errors.ConfigureAwait(false);
        }
        finally { _process.Dispose(); }
    }
}
