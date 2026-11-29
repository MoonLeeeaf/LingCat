using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.LiveKit.Core;
using LingCat.LiveKit.MewUI;
using LingCat.LiveKit.Rtc;
using MewUI.Material.Controls;

if (OperatingSystem.IsLinux()) { X11Platform.Register(); MewVGX11Backend.Register(); }
else if (OperatingSystem.IsWindows()) { Win32Platform.Register(); Direct2DBackend.Register(); }
else if (OperatingSystem.IsMacOS()) { MacOSPlatform.Register(); MewVGMacOSBackend.Register(); }
else throw new PlatformNotSupportedException();

var window = new Window { Title = "LingCat LiveKit", Padding = Thickness.Zero };
window.Resizable(960, 650, 480, 370, 2200, 1600);
var room = new MeetingRoom();
using var lifetime = new CancellationTokenSource();
var smoke = args.Contains("--smoke");
var closing = false;
var canClose = false;
window.Closing += e =>
{
    if (canClose) return;
    e.Cancel = true;
    if (closing) return;
    closing = true;
    lifetime.Cancel();
    _ = CloseAsync(Application.Current!.Dispatcher!);
};

async Task CloseAsync(IDispatcher dispatcher)
{
    try { await Task.Run(async () => await room.DisposeAsync()).ConfigureAwait(false); }
    catch (Exception ex) { Console.Error.WriteLine($"Leave failed ({ex.GetType().Name})."); Environment.ExitCode = 1; }
    dispatcher.BeginInvoke(() => { Console.WriteLine("Room released."); canClose = true; window.Close(); });
}

Application.Create().OnStartup(() =>
{
    var dispatcher = Application.Current!.Dispatcher!;
    var url = new OutlinedTextField { Label = "LiveKit URL", Text = Environment.GetEnvironmentVariable("LIVEKIT_URL") ?? "wss://" };
    var jwt = new OutlinedTextField(MaterialTextFieldInputType.Password) { Label = "短期 JWT" };
    var state = new Label().Text("尚未加入");
    var participants = new Label().Text("暂无远端参会者").TextTrimming(TextTrimming.CharacterEllipsis);
    var stats = new Label().Text("等待远端视频");
    var join = new FilledButton().Content("加入");
    var leave = new TextButton().Content("离开");
    leave.IsEnabled = false;
    var video = new VideoView(dispatcher);
    bool busy = false;
    int refreshPending = 0;
    string? error = null;

    void Refresh()
    {
        if (closing) return;
        state.Text = error ?? (room.State switch
        {
            MeetingState.Connecting => "正在连接…", MeetingState.Connected => "已连接",
            MeetingState.Reconnecting => "正在重连…", _ => "已离开",
        });
        var people = room.Participants;
        participants.Text = people.Count == 0 ? "暂无远端参会者" : string.Join(" · ", people.Select(p => p.DisplayName.Replace("_", "__")));
        video.Bind(room.Videos.FirstOrDefault()?.Frames);
        if (room.Videos.Count == 0) stats.Text = "等待远端视频";
        if (room.VideoError is { } failure) stats.Text = $"视频接收失败（{failure}）";
        join.IsEnabled = !busy && room.State == MeetingState.Disconnected;
        leave.IsEnabled = !busy && room.State != MeetingState.Disconnected;
    }

    room.Changed += () =>
    {
        if (Interlocked.Exchange(ref refreshPending, 1) != 0) return;
        dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref refreshPending, 0); Refresh(); });
    };

    var clock = Stopwatch.StartNew();
    long lastPresented = 0;
    var timer = new DispatcherTimer().IntervalMs(1000).OnTick(() =>
    {
        if (room.Videos.FirstOrDefault() is not { } active || room.VideoError is not null)
        { clock.Restart(); lastPresented = video.Presented; return; }
        double fps = (video.Presented - lastPresented) / Math.Max(.001, clock.Elapsed.TotalSeconds);
        clock.Restart(); lastPresented = video.Presented;
        stats.Text = $"{fps:F1} FPS · 接收 {active.Frames.Received} · 丢弃 {active.Frames.Dropped} · 绘制 {video.LastRenderMs:F2} ms · 托管内存 {GC.GetTotalMemory(false) / 1048576} MiB";
    });
    timer.Start();
    window.Closed += () => { timer.Stop(); video.Dispose(); };

    async Task ActAsync(bool connect, string? token = null)
    {
        if (busy || closing) return;
        busy = true; error = null; Refresh();
        try
        {
            if (connect)
            {
                if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var address) || string.IsNullOrWhiteSpace(token))
                { error = "请输入 LiveKit URL 和 JWT"; return; }
                jwt.Password = string.Empty;
                var credentials = new LiteralTokenProvider(address, token);
                await Task.Run(() => room.ConnectAsync(credentials, lifetime.Token)).ConfigureAwait(false);
            }
            else await Task.Run(room.DisconnectAsync).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { error = $"{(connect ? "连接" : "离开")}失败（{ex.GetType().Name}）；请检查服务地址、令牌和原生运行库。"; }
        finally { dispatcher.BeginInvoke(() => { busy = false; Refresh(); }); }
    }

    join.Click += () => _ = ActAsync(true, jwt.Password);
    leave.Click += () => _ = ActAsync(false);
    window.Content = new MaterialSurface
    {
        Padding = new Thickness(16),
        Content = new Grid().Rows("Auto,Auto,*,Auto").Children(
            new Grid().Columns("*,*,Auto,Auto").Children(url.Margin(0, 0, 8, 0).GridPosition(0, 0),
                jwt.Margin(0, 0, 8, 0).GridPosition(0, 1), join.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 2),
                leave.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 3)).GridPosition(0, 0),
            new StackPanel().Spacing(4).Children(state, participants).Margin(0, 8, 0, 8).GridPosition(1, 0),
            video.GridPosition(2, 0), stats.Margin(0, 8, 0, 0).GridPosition(3, 0)),
    };

    if (smoke)
    {
        bool done = false;
        var watchdog = new DispatcherTimer().IntervalMs(25000).OnTick(() =>
        {
            if (done) return;
            Console.Error.WriteLine($"No rendered remote video: {state.Text}; {stats.Text}");
            Environment.ExitCode = 1;
            window.Close();
        });
        watchdog.Start();
        window.Closed += watchdog.Stop;
        video.FramePainted += frame =>
        {
            if (done || video.Presented < 12) return;
            done = true;
            Console.WriteLine($"Rendered {video.Presented} remote frames: {frame.Width}x{frame.Height} {frame.Format}; {video.PathDescription}");
            var finish = new DispatcherTimer().IntervalMs(2000);
            finish.Tick += () => { finish.Stop(); window.Close(); };
            finish.Start();
        };
        _ = ActAsync(true, Environment.GetEnvironmentVariable("LIVEKIT_TOKEN"));
    }
}).Run(window);

sealed class LiteralTokenProvider(Uri url, string token) : ITokenProvider
{
    public ValueTask<RoomCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new RoomCredentials(url, token));
    }
}
