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
var room = new MeetingRoom(maxVideos: 4);
using var lifetime = new CancellationTokenSource();
var smoke = args.Contains("--smoke");
int expectedTracks = args.Contains("--four-tracks") ? 4 : 1;
bool expect1080p = args.Contains("--expect-1080p");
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
    var grid = new VideoGrid();
    var tiles = new Dictionary<string, (ParticipantTile Tile, Button Pause, Button Quality)>();
    var waiting = new Label().Text("等待远端视频").HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center);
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
        var videos = room.Videos;
        foreach (var sid in tiles.Keys.Where(sid => !videos.Any(v => v.Video.Sid == sid)).ToArray())
        {
            grid.Remove(tiles[sid].Tile.Root);
            tiles[sid].Tile.Dispose();
            tiles.Remove(sid);
        }
        foreach (var track in videos)
        {
            var sid = track.Video.Sid;
            if (!tiles.TryGetValue(sid, out var entry))
            {
                var pause = new TextButton().Content("暂停");
                var quality = new TextButton().Content("质量");
                var tile = new ParticipantTile(dispatcher, new StackPanel().Horizontal().Children(quality, pause));
                pause.Click += () =>
                {
                    if (room.Videos.FirstOrDefault(v => v.Video.Sid == sid) is { } current)
                        _ = ControlAsync(() => room.SetVideoPaused(sid, !current.Paused));
                };
                int qualityIndex = 2;
                quality.Click += () =>
                {
                    var next = (qualityIndex + 1) % 3;
                    _ = ControlAsync(() => room.SetVideoQuality(sid, (RemoteVideoQuality)next), () =>
                    {
                        qualityIndex = next;
                        quality.Content(next == 0 ? "低" : next == 1 ? "中" : "高");
                    });
                };
                entry = (tile, pause, quality);
                tiles.Add(sid, entry);
                grid.Add(tile.Root);
            }
            entry.Pause.Content(track.Paused ? "继续" : "暂停");
            entry.Pause.IsEnabled = room.State == MeetingState.Connected;
            entry.Quality.IsVisible = track.Simulcast;
            entry.Quality.IsEnabled = room.State == MeetingState.Connected && !track.Paused;
            var available = room.State == MeetingState.Connected && !track.Muted && !track.Paused;
            entry.Tile.Update($"{(track.Speaking ? "● " : "")}{track.Participant.DisplayName} · {track.Video.Name}",
                available ? track.Video.Frames : null,
                track.Paused ? "已暂停" : track.Muted ? "视频已关闭" : room.State == MeetingState.Reconnecting ? "正在重连…" : "等待视频");
        }
        grid.Reflow();
        waiting.IsVisible = videos.Count == 0;
        waiting.Text = room.VideoError is { } failure ? $"视频接收失败（{failure}）" : "等待远端视频";
        join.IsEnabled = !busy && room.State == MeetingState.Disconnected;
        leave.IsEnabled = !busy && room.State != MeetingState.Disconnected;
    }

    async Task ControlAsync(Action action, Action? success = null)
    {
        try { await Task.Run(action).ConfigureAwait(false); dispatcher.BeginInvoke(() => { if (!closing) success?.Invoke(); }); }
        catch (Exception ex) { dispatcher.BeginInvoke(() => { if (!closing) window.ShowToast($"订阅设置失败（{ex.GetType().Name}）"); }); }
    }

    room.Changed += () =>
    {
        if (Interlocked.Exchange(ref refreshPending, 1) != 0) return;
        dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref refreshPending, 0); Refresh(); });
    };

    var clock = Stopwatch.StartNew();
    var process = Process.GetCurrentProcess();
    var lastCpu = process.TotalProcessorTime;
    bool smokeDone = false;
    string? smokePausedSid = null;
    long smokeResumeBaseline = -1;
    bool smokeControlPending = false;
    async Task ToggleSmokeTrackAsync(string sid, bool paused)
    {
        try
        {
            await Task.Run(() => room.SetVideoPaused(sid, paused)).ConfigureAwait(false);
            dispatcher.BeginInvoke(() => smokeControlPending = false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Smoke subscription control failed ({ex.GetType().Name}).");
            dispatcher.BeginInvoke(() => { Environment.ExitCode = 1; window.Close(); });
        }
    }
    var timer = new DispatcherTimer().IntervalMs(1000).OnTick(() =>
    {
        double seconds = Math.Max(.001, clock.Elapsed.TotalSeconds);
        clock.Restart();
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        foreach (var entry in tiles.Values) entry.Tile.UpdateStats(seconds);
        stats.Text = $"视频 {tiles.Count}/4 · CPU {(cpu - lastCpu).TotalSeconds / seconds * 100:F0}% · 内存 {process.WorkingSet64 / 1048576} MiB";
        lastCpu = cpu;
        if (smoke && !smokeDone && tiles.Count >= expectedTracks)
        {
            if (smokeControlPending) return;
            if (smokePausedSid is null)
            {
                if (!tiles.Values.All(t => t.Tile.Video.Presented >= 12 &&
                    t.Tile.Video.LastPresentedFrame is { } frame &&
                    (!expect1080p || frame is { Width: 1920, Height: 1080 }))) return;
                smokePausedSid = tiles.Keys.First();
                smokeControlPending = true;
                _ = ToggleSmokeTrackAsync(smokePausedSid, true);
                return;
            }
            if (!tiles.TryGetValue(smokePausedSid, out var tested)) return;
            if (smokeResumeBaseline < 0)
            {
                if (tested.Tile.Frames is not null) return;
                smokeResumeBaseline = tested.Tile.Video.Presented;
                smokeControlPending = true;
                _ = ToggleSmokeTrackAsync(smokePausedSid, false);
                return;
            }
            if (tested.Tile.Video.Presented < smokeResumeBaseline + 12 || !tiles.Values.All(t =>
                t.Tile.Video.LastPresentedFrame is { } frame && (!expect1080p || frame is { Width: 1920, Height: 1080 }))) return;
            smokeDone = true;
            Console.WriteLine("Remote video paused and resumed.");
            foreach (var (sid, entry) in tiles)
            {
                var video = entry.Tile.Video;
                var frame = video.LastPresentedFrame!.Value;
                Console.WriteLine($"{sid}: {frame.Width}x{frame.Height} {frame.Format}, rendered {video.Presented} frames; {video.PathDescription}");
            }
            window.Close();
        }
    });
    timer.Start();
    window.Closed += () => { timer.Stop(); foreach (var entry in tiles.Values) entry.Tile.Dispose(); process.Dispose(); };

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
            new Grid().Children(grid, waiting).GridPosition(2, 0), stats.Margin(0, 8, 0, 0).GridPosition(3, 0)),
    };

    if (smoke)
    {
        var watchdog = new DispatcherTimer().IntervalMs(25000).OnTick(() =>
        {
            if (smokeDone) return;
            Console.Error.WriteLine($"Expected {expectedTracks} rendered tracks: {state.Text}; {stats.Text}");
            Environment.ExitCode = 1;
            window.Close();
        });
        watchdog.Start();
        window.Closed += watchdog.Stop;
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
