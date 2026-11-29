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
            var leave = new SvgIconButton("call_end", "挂断", tonal: true);
            var close = new SvgIconButton("close", "关闭窗口");
            var end = new TextButton().Content("结束会议");
            end.IsVisible = endMeeting is not null;
            leave.IsEnabled = false;
            var grid = new VideoGrid();
            var strip = new StackPanel().Horizontal().Spacing(6);
            var thumbnails = new ScrollViewer().HorizontalScroll(ScrollMode.Auto).VerticalScroll(ScrollMode.Disabled).Content(strip);
            var overview = new SvgIconButton("grid", "返回网格");
            var settings = new SvgIconButton("settings", "会议设置");
            var fullscreen = new SvgIconButton("fullscreen", "全屏");
            ParticipantTile? focused = null;
            bool useGrid = false;
            var displayed = new List<ParticipantTile>();
            Button FocusButton(Func<ParticipantTile> tile) => new SvgIconButton("zoom_out_map", "放大画面").OnClick(() =>
            {
                focused = tile(); useGrid = false; Refresh();
            });
            string cameraDevice = Environment.GetEnvironmentVariable("LIVEKIT_CAMERA_DEVICE") ??
                (OperatingSystem.IsLinux() ? "/dev/video0" : OperatingSystem.IsMacOS() ? "0" : string.Empty);
            var camera = new SvgIconButton("camera_off", "开启摄像头");
            var screen = new SvgIconButton("screen_share", "共享屏幕");
            screen.IsVisible = OperatingSystem.IsLinux();
            var screenFocus = new SvgIconButton("zoom_out_map", "放大共享画面");
            var localScreen = new ParticipantTile(dispatcher, screenFocus);
            CancellationTokenSource? screenStart = null;
            bool screenStopping = false;
            string? micDevice = null, speakerDevice = null;
            var mic = new SvgIconButton("mic_off", "开启麦克风");
            var speaker = new SvgIconButton("speaker_off", "开启声音");
            var micOptions = new SvgIconButton("arrow_drop_up", "选择麦克风");
            var speakerOptions = new SvgIconButton("arrow_drop_up", "选择扬声器");
            micOptions.Width = micOptions.MinWidth = speakerOptions.Width = speakerOptions.MinWidth = 28;
            var audioMenu = new ContextMenu { Placement = MenuPlacement.Above, MaxMenuHeight = 280 };
            var chooseDevice = new Command("meeting.select-audio-device");
            bool processMic = false;
            Window? settingsDialog = null;
            var audioStatus = new Label().TextTrimming(TextTrimming.CharacterEllipsis);
            bool audioBusy = false;
            var cameraFocus = new SvgIconButton("zoom_out_map", "放大摄像头");
            var local = new ParticipantTile(dispatcher, cameraFocus);
            local.Video.Mirror = true;
            bool cameraBusy = false;
            var tiles = new Dictionary<string, (ParticipantTile Tile, Button Pause, Button Quality)>();
            var placeholders = new Dictionary<string, ParticipantTile>();
            var waiting = new Label().Text("等待远端视频").HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center);
            bool busy = false;
            int refreshPending = 0;
            string? error = null;
            window.Commands.Register<(bool Microphone, string? Name)>(chooseDevice, choice => SelectAudio(choice.Microphone, choice.Name));
            screenFocus.Click += () => { focused = localScreen; useGrid = false; Refresh(); };
            cameraFocus.Click += () => { focused = local; useGrid = false; Refresh(); };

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
                bool inRoom = room.State is MeetingState.Connected or MeetingState.Reconnecting;
                participants.Text = inRoom ? $"{people.Count + 1} 人在会" : string.Empty;
                var videos = room.Videos;
                var preview = room.CameraPreview;
                local.Update("我 · 摄像头", preview, "摄像头已关闭");
                cameraFocus.IsVisible = preview is not null;
                camera.Set(preview is null ? "camera_off" : "camera", preview is null ? "开启摄像头" : "关闭摄像头");
                camera.IsEnabled = !busy && !cameraBusy && room.State == MeetingState.Connected;
                var screenPreview = room.ScreenPreview;
                localScreen.Update("正在共享 · 本地预览", screenPreview, "等待共享画面");
                screen.Set(screenStart is not null || screenPreview is not null ? "stop_screen_share" : "screen_share",
                    screenStart is not null ? "取消共享" : screenPreview is not null ? "停止共享" : "共享屏幕");
                screen.IsEnabled = !busy && !screenStopping && room.State == MeetingState.Connected;
                mic.Set(room.MicrophoneRunning ? "mic" : "mic_off", room.MicrophoneRunning ? "关闭麦克风" : "开启麦克风");
                speaker.Set(room.SpeakerRunning ? "speaker" : "speaker_off", room.SpeakerRunning ? "关闭声音" : "开启声音");
                mic.IsEnabled = speaker.IsEnabled = !busy && !audioBusy && room.State == MeetingState.Connected;
                micOptions.IsEnabled = speakerOptions.IsEnabled = !busy && !audioBusy;
                audioStatus.Text = room.ScreenError ?? room.AudioError ?? room.CameraError ?? string.Empty;
                audioStatus.IsVisible = audioStatus.Text.Length != 0;
                foreach (var sid in tiles.Keys.Where(sid => !videos.Any(v => v.Video.Sid == sid)).ToArray())
                {
                    grid.Remove(tiles[sid].Tile.Root);
                    strip.Remove(tiles[sid].Tile.Root);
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
                        ParticipantTile tile = null!;
                        tile = new ParticipantTile(dispatcher, new StackPanel().Horizontal().Children(quality, pause, FocusButton(() => tile)));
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
                var withoutVideo = people.Where(p => !videos.Any(v => v.Video.ParticipantIdentity == p.Identity)).ToArray();
                foreach (var identity in placeholders.Keys.Where(id => !withoutVideo.Any(p => p.Identity == id)).ToArray())
                {
                    grid.Remove(placeholders[identity].Root);
                    strip.Remove(placeholders[identity].Root);
                    placeholders[identity].Dispose();
                    placeholders.Remove(identity);
                }
                foreach (var person in withoutVideo)
                {
                    if (!placeholders.TryGetValue(person.Identity, out var tile))
                        placeholders.Add(person.Identity, tile = new ParticipantTile(dispatcher, new StackPanel()));
                    tile.Update(person.DisplayName, null, "暂无视频");
                }

                List<ParticipantTile> visible = [];
                var activeScreen = videos.FirstOrDefault(v => v.IsScreen && !v.Muted);
                ParticipantTile? automatic = activeScreen is not null ? tiles[activeScreen.Video.Sid].Tile : screenPreview is not null ? localScreen : null;
                if (inRoom)
                {
                    visible.AddRange(videos.OrderByDescending(v => v.IsScreen).Select(v => tiles[v.Video.Sid].Tile));
                    if (screenPreview is not null) visible.Add(localScreen);
                    if (preview is not null || screenPreview is null) visible.Add(local);
                    visible.AddRange(withoutVideo.Select(p => placeholders[p.Identity]));
                }
                if (!inRoom) useGrid = false;
                if (focused is not null && !visible.Contains(focused)) focused = null;
                var primary = focused ?? (!useGrid ? automatic : null);
                var large = primary is null ? visible : [primary];
                var small = primary is null ? [] : visible.Where(t => t != primary).ToList();
                var layout = large.Concat(small).ToList();
                if (!displayed.SequenceEqual(layout) || grid.Children.Count != large.Count)
                {
                    foreach (var child in grid.Children.ToArray()) grid.Remove(child);
                    foreach (var child in strip.Children.ToArray()) strip.Remove(child);
                    foreach (var tile in large) { tile.Root.Width = tile.Root.Height = double.NaN; grid.Add(tile.Root); }
                    foreach (var tile in small) { tile.Root.Width = 220; tile.Root.Height = 126; strip.Add(tile.Root); }
                    displayed = layout;
                    grid.Reflow();
                }
                thumbnails.IsVisible = small.Count != 0;
                overview.IsVisible = primary is not null;
                fullscreen.IsVisible = primary is not null || window.WindowState == WindowState.FullScreen;
                fullscreen.Set(window.WindowState == WindowState.FullScreen ? "fullscreen_exit" : "fullscreen",
                    window.WindowState == WindowState.FullScreen ? "退出全屏" : "全屏");
                waiting.IsVisible = visible.Count == 0;
                waiting.Text = room.VideoError is { } failure ? $"视频接收失败（{failure}）" : state.Text;
                join.IsEnabled = !busy && room.State == MeetingState.Disconnected;
                leave.IsEnabled = tokenProvider is not null || (!busy && room.State != MeetingState.Disconnected);
                end.IsEnabled = !busy && room.State == MeetingState.Connected;
            }

            async Task AudioActionAsync(Func<Task> action, Action? onSuccess = null)
            {
                if (busy || audioBusy || closing) return;
                audioBusy = true;
                Refresh();
                bool succeeded = false;
                try { await action().ConfigureAwait(false); succeeded = true; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        if (!closing) window.ShowToast(ex is IOException or DllNotFoundException ? ex.Message : $"音频操作失败（{ex.GetType().Name}）");
                    });
                }
                finally
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        audioBusy = false;
                        Refresh();
                        if (succeeded && !closing) onSuccess?.Invoke();
                    });
                }
            }

            void ToggleAudio(bool microphone)
            {
                var name = microphone ? micDevice : speakerDevice;
                bool process = processMic;
                _ = AudioActionAsync(() => Task.Run(() => microphone
                    ? room.MicrophoneRunning ? room.StopMicrophoneAsync() : room.StartMicrophoneAsync(name, process, lifetimeToken)
                    : room.SpeakerRunning ? room.StopSpeakerAsync() : room.StartSpeakerAsync(name, lifetimeToken)));
            }

            void OpenAudioMenu(bool microphone)
            {
                var anchor = microphone ? micOptions : speakerOptions;
                IReadOnlyList<string> names = [];
                _ = AudioActionAsync(async () =>
                {
                    var devices = await Task.Run(AudioDeviceManager.Enumerate).ConfigureAwait(false);
                    names = microphone ? devices.Inputs : devices.Outputs;
                }, () =>
                {
                    if (busy || settingsDialog is not null) return;
                    var current = microphone ? micDevice : speakerDevice;
                    audioMenu.Items.Clear();
                    AddDevice(microphone ? "系统默认麦克风" : "系统默认扬声器", null);
                    foreach (var name in names) AddDevice(name, name);
                    audioMenu.Show(anchor);

                    void AddDevice(string label, string? name) => audioMenu.AddItem(
                        $"{(name == current ? "✓  " : "    ")}{label.Replace("_", "__")}", chooseDevice, (microphone, name));
                });
            }

            void SelectAudio(bool microphone, string? name)
            {
                var previous = microphone ? micDevice : speakerDevice;
                if (previous == name || closing || busy || audioBusy) return;
                if (!(microphone ? room.MicrophoneRunning : room.SpeakerRunning)) { Save(); return; }
                if (room.State != MeetingState.Connected) return;
                bool process = processMic;
                _ = AudioActionAsync(async () =>
                {
                    await Task.Run(async () =>
                    {
                        Task Start(string? device) => microphone
                            ? room.StartMicrophoneAsync(device, process, lifetimeToken)
                            : room.StartSpeakerAsync(device, lifetimeToken);
                        try { await Start(name).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException && !lifetimeToken.IsCancellationRequested)
                        {
                            if (room.State == MeetingState.Connected)
                                try { await Start(previous).ConfigureAwait(false); }
                                catch (Exception) { /* Keep the original device error. */ }
                            throw;
                        }
                    }).ConfigureAwait(false);
                }, Save);

                void Save() { if (microphone) micDevice = name; else speakerDevice = name; }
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
                var settings = new CameraSettings(cameraDevice.Trim(), TestPattern: args.Contains("--camera-test-pattern"));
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
            window.Closing += _ => settingsDialog?.Close();
            window.Closed += () => { timer.Stop(); audioMenu.Dispose(); foreach (var entry in tiles.Values) entry.Tile.Dispose(); foreach (var tile in placeholders.Values) tile.Dispose(); local.Dispose(); localScreen.Dispose(); process.Dispose(); lifetime.Dispose(); };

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
            micOptions.Click += () => OpenAudioMenu(true);
            speakerOptions.Click += () => OpenAudioMenu(false);
            overview.Click += () => { if (window.WindowState == WindowState.FullScreen) window.Restore(); focused = null; useGrid = true; Refresh(); };
            fullscreen.Click += () =>
            {
                if (window.WindowState == WindowState.FullScreen) window.Restore();
                else window.WindowState = WindowState.FullScreen;
                Refresh();
            };
            close.Click += window.Close;
            settings.Click += () => _ = ShowSettingsAsync();
            async Task ShowSettingsAsync()
            {
                if (closing || settingsDialog is not null) return;
                var dialog = new Window { Title = "会议设置", Padding = Thickness.Zero };
                dialog.Resizable(460, 300, 360, 260, 800, 600);
                var device = new OutlinedTextField { Label = "摄像头设备", Text = cameraDevice, IsEnabled = !cameraBusy && room.CameraPreview is null };
                dialog.Closing += _ => cameraDevice = device.Text;
                var processing = new MaterialCheckBox
                {
                    Content = new Label().Text("麦克风降噪 / 自动增益（下次开启时生效）"),
                    IsChecked = processMic,
                };
                processing.CheckedChanged += value => processMic = value == true;
                var metrics = new Label().Text(stats.Text);
                var update = new DispatcherTimer().IntervalMs(1000).OnTick(() => metrics.Text = stats.Text);
                var dismiss = new TextButton().Content("关闭").OnClick(dialog.Close);
                dialog.PreviewKeyDown += e => { if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); } };
                dialog.Content = new MaterialSurface
                {
                    Variant = MaterialSurfaceVariant.Dialog,
                    CornerRadius = 0,
                    Padding = new Thickness(24),
                    Content = new Grid().Rows("*,Auto").Children(
                        new ScrollViewer().VerticalScroll(ScrollMode.Auto).Content(new StackPanel().Spacing(12).Children(
                            new Label().Text("会议设置").FontSize(22), device, processing, metrics)).GridPosition(0, 0),
                        dismiss.HorizontalAlignment(HorizontalAlignment.Right).GridPosition(1, 0)),
                };
                settingsDialog = dialog;
                update.Start();
                try { await dialog.ShowDialogAsync(window); }
                catch (Exception ex) { if (!closing) window.ShowToast($"无法打开会议设置（{ex.GetType().Name}）"); }
                finally { update.Stop(); settingsDialog = null; }
            }
            window.PreviewKeyDown += e =>
            {
                if (e.Key != Key.Escape || window.WindowState != WindowState.FullScreen) return;
                window.Restore(); Refresh();
                e.Handled = true;
            };
            window.Content = new MaterialSurface
            {
                Padding = new Thickness(16),
                Content = new Grid().Rows("Auto,*,Auto,Auto").Children(
                    new StackPanel().Spacing(6).Children(
                        new Grid().Columns("*,Auto,Auto,Auto,Auto").Children(
                            new StackPanel().Children(new Label().Text(window.Title), participants).GridPosition(0, 0),
                            state.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 1),
                            overview.GridPosition(0, 2), fullscreen.GridPosition(0, 3), close.GridPosition(0, 4)),
                        tokenProvider is null ? new Grid().Columns("*,*,Auto").Children(url.Margin(0, 0, 8, 0).GridPosition(0, 0),
                            jwt.Margin(0, 0, 8, 0).GridPosition(0, 1), join.GridPosition(0, 2)) : join.Content("重试加入").HorizontalAlignment(HorizontalAlignment.Left),
                        audioStatus).Margin(0, 0, 0, 8).GridPosition(0, 0),
                    new Grid().Children(grid, waiting).GridPosition(1, 0),
                    thumbnails.GridPosition(2, 0),
                    new Grid().Columns("*,Auto,*").Children(
                        new StackPanel().Horizontal().Spacing(4).Children(
                            new StackPanel().Horizontal().Children(mic, micOptions),
                            new StackPanel().Horizontal().Children(speaker, speakerOptions), camera, screen, end, leave).GridPosition(0, 1),
                        settings.HorizontalAlignment(HorizontalAlignment.Right).GridPosition(0, 2)
                    ).Margin(0, 8, 0, 0).GridPosition(3, 0)),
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
