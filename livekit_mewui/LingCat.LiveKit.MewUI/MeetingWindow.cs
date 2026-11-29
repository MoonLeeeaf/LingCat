using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.LiveKit.Core;
using LingCat.LiveKit.Media;
using LingCat.LiveKit.Rtc;
using MewUI.Material.Controls;

namespace LingCat.LiveKit.MewUI;

public static class MeetingWindow
{
    public static Task Attach(Window window, string[] args, ITokenProvider? tokenProvider = null, Func<CancellationToken, Task>? endMeeting = null)
    {
        var dispatcher = Application.Current!.Dispatcher!;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var room = new MeetingRoom(maxVideos: 4);
        var lifetime = new CancellationTokenSource();
        var lifetimeToken = lifetime.Token;
        var smoke = tokenProvider is null && args.Contains("--smoke");
        int expectedTracks = args.Contains("--four-tracks") ? 4 : 1;
        bool expect1080p = args.Contains("--expect-1080p");
        bool expectScreen = args.Contains("--expect-screen");
        var closing = false;
        var canClose = false;
        window.Closing += e =>
        {
            if (canClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            lifetime.Cancel();
            _ = CloseAsync();
        };

        async Task CloseAsync()
        {
            try { await Task.Run(async () => await room.DisposeAsync()).ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"Leave failed ({ex.GetType().Name})."); if (smoke) Environment.ExitCode = 1; }
            finally { closed.TrySetResult(); }
            dispatcher.BeginInvoke(() => { Console.WriteLine("Room released."); canClose = true; window.Close(); });
        }

        AttachContent();
        return closed.Task;

        void AttachContent()
        {
            var url = new OutlinedTextField { Label = "LiveKit URL", Text = Environment.GetEnvironmentVariable("LIVEKIT_URL") ?? "wss://" };
            var jwt = new OutlinedTextField(MaterialTextFieldInputType.Password) { Label = "短期 JWT" };
            var state = new Label().Text("尚未加入");
            var participants = new Label().Text("暂无远端参会者").TextTrimming(TextTrimming.CharacterEllipsis);
            var stats = new Label().Text("等待远端视频");
            var join = new FilledButton().Content("加入");
            var leave = new TextButton().Content("离开");
            var end = new TextButton().Content("结束会议");
            end.IsVisible = endMeeting is not null;
            leave.IsEnabled = false;
            var grid = new VideoGrid();
            var device = new OutlinedTextField
            {
                Label = "摄像头设备",
                Text = Environment.GetEnvironmentVariable("LIVEKIT_CAMERA_DEVICE") ??
                    (OperatingSystem.IsLinux() ? "/dev/video0" : OperatingSystem.IsMacOS() ? "0" : string.Empty),
            };
            var camera = new TextButton().Content("开启摄像头");
            var screen = new TextButton().Content("共享屏幕");
            screen.IsVisible = OperatingSystem.IsLinux();
            var localScreen = new ParticipantTile(dispatcher, new StackPanel());
            CancellationTokenSource? screenStart = null;
            bool screenStopping = false;
            var micDevice = new ComboBox().Items(["默认麦克风"]).SelectedIndex(0);
            var speakerDevice = new ComboBox().Items(["默认扬声器"]).SelectedIndex(0);
            var mic = new TextButton().Content("开启麦克风");
            var speaker = new TextButton().Content("开启声音");
            var refreshDevices = new TextButton().Content("刷新音频设备");
            var processMic = new MaterialCheckBox { Content = new Label().Text("降噪 / 自动增益") };
            var audioStatus = new Label().TextTrimming(TextTrimming.CharacterEllipsis);
            bool audioBusy = false;
            var local = new ParticipantTile(dispatcher, new StackPanel());
            local.Video.Mirror = true;
            bool cameraBusy = false;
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
                    MeetingState.Connecting => "正在连接…",
                    MeetingState.Connected => "已连接",
                    MeetingState.Reconnecting => "正在重连…",
                    _ => "已离开",
                });
                var people = room.Participants;
                participants.Text = people.Count == 0 ? "暂无远端参会者" : string.Join(" · ", people.Select(p => p.DisplayName.Replace("_", "__")));
                var videos = room.Videos;
                var preview = room.CameraPreview;
                local.Update("本地摄像头", preview, "等待摄像头画面");
                if (preview is not null && !grid.Children.Contains(local.Root)) grid.Add(local.Root);
                if (preview is null && grid.Children.Contains(local.Root)) grid.Remove(local.Root);
                camera.Content(preview is null ? "开启摄像头" : "关闭摄像头");
                camera.IsEnabled = !busy && !cameraBusy && room.State == MeetingState.Connected;
                device.IsEnabled = !busy && !cameraBusy && preview is null;
                var screenPreview = room.ScreenPreview;
                localScreen.Update("正在共享 · 本地预览", screenPreview, "等待共享画面");
                if (screenPreview is not null && !grid.Children.Contains(localScreen.Root)) grid.Add(localScreen.Root);
                if (screenPreview is null && grid.Children.Contains(localScreen.Root)) grid.Remove(localScreen.Root);
                screen.Content(screenStart is not null ? "取消共享" : screenPreview is not null ? "停止共享" : "共享屏幕");
                screen.IsEnabled = !busy && !screenStopping && room.State == MeetingState.Connected;
                mic.Content(room.MicrophoneRunning ? "关闭麦克风" : "开启麦克风");
                speaker.Content(room.SpeakerRunning ? "关闭声音" : "开启声音");
                mic.IsEnabled = speaker.IsEnabled = !busy && !audioBusy && room.State == MeetingState.Connected;
                micDevice.IsEnabled = processMic.IsEnabled = !busy && !audioBusy && !room.MicrophoneRunning;
                speakerDevice.IsEnabled = !busy && !audioBusy && !room.SpeakerRunning;
                refreshDevices.IsEnabled = !busy && !audioBusy && !room.MicrophoneRunning && !room.SpeakerRunning;
                audioStatus.Text = room.ScreenError ?? room.AudioError ?? room.CameraError ?? string.Empty;
                audioStatus.IsVisible = audioStatus.Text.Length != 0;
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
                    entry.Tile.Update($"{(track.Speaking ? "● " : "")}{track.Participant.DisplayName} · {(track.IsScreen ? "屏幕共享" : track.Video.Name)}",
                        available ? track.Video.Frames : null,
                        track.Paused ? "已暂停" : track.Muted ? "视频已关闭" : room.State == MeetingState.Reconnecting ? "正在重连…" : "等待视频");
                }
                grid.Reflow();
                waiting.IsVisible = videos.Count == 0 && preview is null && screenPreview is null;
                waiting.Text = room.VideoError is { } failure ? $"视频接收失败（{failure}）" : "等待远端视频";
                join.IsEnabled = !busy && room.State == MeetingState.Disconnected;
                leave.IsEnabled = tokenProvider is not null || (!busy && room.State != MeetingState.Disconnected);
                end.IsEnabled = !busy && room.State == MeetingState.Connected;
            }

            async Task AudioActionAsync(Func<Task> action)
            {
                if (busy || audioBusy || closing) return;
                audioBusy = true;
                Refresh();
                try { await action().ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        if (!closing) window.ShowToast(ex is IOException or DllNotFoundException ? ex.Message : $"音频操作失败（{ex.GetType().Name}）");
                    });
                }
                finally { dispatcher.BeginInvoke(() => { audioBusy = false; Refresh(); }); }
            }

            void ToggleAudio(bool microphone)
            {
                var selector = microphone ? micDevice : speakerDevice;
                var name = selector.SelectedIndex > 0 ? selector.SelectedText : null;
                bool process = processMic.IsChecked == true;
                _ = AudioActionAsync(() => Task.Run(() => microphone
                    ? room.MicrophoneRunning ? room.StopMicrophoneAsync() : room.StartMicrophoneAsync(name, process, lifetimeToken)
                    : room.SpeakerRunning ? room.StopSpeakerAsync() : room.StartSpeakerAsync(name, lifetimeToken)));
            }

            async Task RefreshDevicesAsync()
            {
                var devices = await Task.Run(AudioDeviceManager.Enumerate).ConfigureAwait(false);
                dispatcher.BeginInvoke(() =>
                {
                    if (closing) return;
                    UpdateDevices(micDevice, "默认麦克风", devices.Inputs);
                    UpdateDevices(speakerDevice, "默认扬声器", devices.Outputs);
                });
            }

            static void UpdateDevices(ComboBox selector, string fallback, IReadOnlyList<string> names)
            {
                string? selected = selector.SelectedIndex > 0 ? selector.SelectedText : null;
                string[] options = [fallback, .. names];
                selector.Items(options).SelectedIndex(selected is null ? 0 : Math.Max(0, Array.IndexOf(options, selected, 1)));
            }

            async Task ToggleScreenAsync()
            {
                if (closing || busy || screenStopping) return;
                if (screenStart is not null) { screenStart.Cancel(); return; }
                bool stop = room.ScreenPreview is not null;
                var request = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                if (stop) screenStopping = true; else screenStart = request;
                Refresh();
                try
                {
                    if (stop) await Task.Run(room.StopScreenAsync).ConfigureAwait(false);
                    else await Task.Run(() => room.StartScreenAsync(new ScreenSettings(args.Contains("--screen-test-pattern")), request.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        if (!closing) window.ShowToast(ex is IOException ? ex.Message : $"屏幕共享失败（{ex.GetType().Name}）");
                    });
                }
                finally { dispatcher.BeginInvoke(() => { screenStart = null; request.Dispose(); screenStopping = false; Refresh(); }); }
            }

            async Task ToggleCameraAsync()
            {
                if (cameraBusy || busy || closing) return;
                var settings = new CameraSettings(device.Text.Trim(), TestPattern: args.Contains("--camera-test-pattern"));
                bool stop = room.CameraPreview is not null;
                cameraBusy = true;
                Refresh();
                try
                {
                    if (stop) await Task.Run(room.StopCameraAsync).ConfigureAwait(false);
                    else await Task.Run(() => room.StartCameraAsync(settings, lifetimeToken)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        if (!closing) window.ShowToast(ex is IOException or ArgumentException ? ex.Message : $"摄像头操作失败（{ex.GetType().Name}）");
                    });
                }
                finally { dispatcher.BeginInvoke(() => { cameraBusy = false; Refresh(); }); }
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
                local.UpdateStats(seconds);
                localScreen.UpdateStats(seconds);
                stats.Text = $"视频 {tiles.Count}/4 · CPU {(cpu - lastCpu).TotalSeconds / seconds * 100:F0}% · 内存 {process.WorkingSet64 / 1048576} MiB";
                lastCpu = cpu;
                if (smoke && !smokeDone && tiles.Count >= expectedTracks)
                {
                    if (smokeControlPending) return;
                    if (smokePausedSid is null)
                    {
                        string? screenSid = room.Videos.FirstOrDefault(v => v.IsScreen && tiles.TryGetValue(v.Video.Sid, out var tile) &&
                            tile.Tile.Video.LastPresentedFrame is { Width: 1280, Height: 720 })?.Video.Sid;
                        if (expectScreen && screenSid is null) return;
                        if (!tiles.Values.All(t => t.Tile.Video.Presented >= 12 &&
                            t.Tile.Video.LastPresentedFrame is { } frame &&
                            (!expect1080p || frame is { Width: 1920, Height: 1080 }))) return;
                        smokePausedSid = expectScreen ? screenSid! : tiles.Keys.First();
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
            window.Closed += () => { timer.Stop(); foreach (var entry in tiles.Values) entry.Tile.Dispose(); local.Dispose(); localScreen.Dispose(); process.Dispose(); lifetime.Dispose(); };

            async Task ActAsync(bool connect, string? token = null)
            {
                if (busy || closing) return;
                busy = true; error = null; Refresh();
                try
                {
                    if (connect)
                    {
                        var credentials = tokenProvider;
                        if (credentials is null)
                        {
                            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var address) || string.IsNullOrWhiteSpace(token))
                            { error = "请输入 LiveKit URL 和 JWT"; return; }
                            jwt.Password = string.Empty;
                            credentials = new LiteralTokenProvider(address, token);
                        }
                        await Task.Run(() => room.ConnectAsync(credentials, lifetimeToken)).ConfigureAwait(false);
                    }
                    else { screenStart?.Cancel(); await Task.Run(room.DisconnectAsync).ConfigureAwait(false); }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex) { error = $"{(connect ? "连接" : "离开")}失败（{ex.GetType().Name}）；请检查服务地址、令牌和原生运行库。"; }
                finally { dispatcher.BeginInvoke(() => { busy = false; Refresh(); }); }
            }

            join.Click += () => _ = ActAsync(true, jwt.Password);
            leave.Click += () => { if (tokenProvider is not null) window.Close(); else _ = ActAsync(false); };
            end.Click += () => _ = EndAsync();
            async Task EndAsync()
            {
                if (closing || busy || endMeeting is null) return;
                busy = true;
                Refresh();
                try { await endMeeting(lifetimeToken).ConfigureAwait(false); dispatcher.BeginInvoke(() => { if (!closing) window.Close(); }); }
                catch (OperationCanceledException) when (closing) { }
                catch (Exception ex) { dispatcher.BeginInvoke(() => { if (!closing) window.ShowToast($"结束会议失败（{ex.GetType().Name}）"); }); }
                finally { dispatcher.BeginInvoke(() => { busy = false; Refresh(); }); }
            }
            camera.Click += () => _ = ToggleCameraAsync();
            screen.Click += () => _ = ToggleScreenAsync();
            mic.Click += () => ToggleAudio(true);
            speaker.Click += () => ToggleAudio(false);
            refreshDevices.Click += () => _ = AudioActionAsync(RefreshDevicesAsync);
            window.Content = new MaterialSurface
            {
                Padding = new Thickness(16),
                Content = new Grid().Rows("Auto,Auto,*,Auto").Children(
                    (tokenProvider is null ? new Grid().Columns("*,*,Auto,Auto").Children(url.Margin(0, 0, 8, 0).GridPosition(0, 0),
                        jwt.Margin(0, 0, 8, 0).GridPosition(0, 1), join.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 2),
                        leave.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 3)) :
                        new Grid().Columns("*,Auto,Auto,Auto").Children(join.Content("重试加入").GridPosition(0, 1),
                            end.GridPosition(0, 2), leave.GridPosition(0, 3))).GridPosition(0, 0),
                    new StackPanel().Spacing(4).Children(state, participants,
                         new Grid().Columns("*,Auto").Children(device.GridPosition(0, 0),
                             camera.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 1)),
                         new Grid().Columns("*,Auto,*,Auto").Children(micDevice.GridPosition(0, 0), mic.GridPosition(0, 1),
                             speakerDevice.GridPosition(0, 2), speaker.GridPosition(0, 3)),
                         new StackPanel().Horizontal().Children(refreshDevices, processMic, screen), audioStatus).Margin(0, 8, 0, 8).GridPosition(1, 0),
                    new Grid().Children(grid, waiting).GridPosition(2, 0), stats.Margin(0, 8, 0, 0).GridPosition(3, 0)),
            };

            Refresh();
            if (tokenProvider is not null) _ = ActAsync(true);
            else if (smoke)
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
        }
    }
}

sealed class LiteralTokenProvider(Uri url, string token) : ITokenProvider
{
    public ValueTask<RoomCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new RoomCredentials(url, token));
    }
}
