using LingCat.LiveKit.Core;
using LingCat.LiveKit.Media;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

public sealed partial class MeetingRoom : IMeetingRoom
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly Dictionary<string, VideoTrackReceiver> _videos = [];
    private readonly Dictionary<string, RemoteTrackPublication> _subscriptions = [];
    private readonly HashSet<string> _paused = [];
    private readonly HashSet<string> _speakers = [];
    private readonly List<Task> _retired = [];
    private readonly int _maxVideos;
    private Room? _room;
    private LocalVideoPublisher? _camera, _screen;
    private bool _disposed;
    private volatile MeetingState _state;
    private volatile string? _videoError;

    public MeetingRoom(int maxVideos = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxVideos, 1);
        _maxVideos = maxVideos;
    }

    public MeetingState State => _state;
    public string? VideoError => _videoError;
    public VideoFrameQueue? CameraPreview { get { lock (_sync) return _camera is { Running: true } c ? c.Preview : null; } }
    public string? CameraError { get { lock (_sync) return _camera?.Error; } }
    public VideoFrameQueue? ScreenPreview { get { lock (_sync) return _screen is { Running: true } s ? s.Preview : null; } }
    public string? ScreenError { get { lock (_sync) return _screen?.Error; } }
    public IReadOnlyList<ParticipantInfo> Participants
    {
        get
        {
            lock (_sync) return _state == MeetingState.Disconnected ? [] :
                _room?.RemoteParticipants.Values.Select(p => new ParticipantInfo(p.Identity, p.Name)).ToArray() ?? [];
        }
    }
    public IReadOnlyList<VideoTileState> Videos
    {
        get
        {
            lock (_sync) return _videos.Values.Select(v =>
            {
                var video = v.Video;
                var publication = v.Publication;
                return new VideoTileState(video, new ParticipantInfo(publication.Participant.Identity, publication.Participant.Name),
                    publication.IsMuted, _paused.Contains(video.Sid), publication.Simulcasted,
                    _speakers.Contains(video.ParticipantIdentity), IsScreen(publication));
            }).ToArray();
        }
    }

    public event Action? Changed;
    public event Action<RoomData>? DataReceived;

    public async Task ConnectAsync(ITokenProvider provider, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await DisconnectCoreAsync().ConfigureAwait(false);
            var credentials = await provider.GetCredentialsAsync(token).ConfigureAwait(false);
            if (credentials.Url.Scheme != "wss" && !(credentials.Url.Scheme == "ws" && credentials.Url.IsLoopback))
                throw new ArgumentException("Use wss:// (ws:// is allowed only for localhost).");
            if (string.IsNullOrWhiteSpace(credentials.Token)) throw new ArgumentException("A room token is required.");

            var room = new Room();
            Bind(room);
            lock (_sync) { _room = room; _state = MeetingState.Connecting; _videoError = null; }
            Changed?.Invoke();
            try
            {
                await room.ConnectAsync(credentials.Url.AbsoluteUri, credentials.Token,
                    new RoomOptions { AutoSubscribe = false, ConnectTimeout = TimeSpan.FromSeconds(15) }, token).ConfigureAwait(false);
                SetState(room, MeetingState.Connected);
            }
            catch { await DisconnectCoreAsync().ConfigureAwait(false); throw; }
        }
        finally { _lifecycle.Release(); }
    }

    private void Bind(Room room)
    {
        room.ParticipantConnected += (_, _) => Changed?.Invoke();
        room.ParticipantDisconnected += (_, p) => Remove(room, v => v.ParticipantIdentity == p.Identity);
        room.ParticipantNameChanged += (_, _) => Changed?.Invoke();
        room.TrackPublished += (_, _) => ReconcileSubscriptions(room);
        room.TrackMuted += (_, _) => Changed?.Invoke();
        room.TrackUnmuted += (_, _) => Changed?.Invoke();
        room.ActiveSpeakersChanged += (_, args) =>
        {
            lock (_sync)
            {
                if (_room != room) return;
                _speakers.Clear();
                _speakers.UnionWith(args.Speakers.Select(p => p.Identity));
            }
            Changed?.Invoke();
        };
        room.TrackSubscribed += (_, args) =>
        {
            if (args.Track is RemoteAudioTrack) { ReconcileAudio(room); return; }
            if (args.Track is not RemoteVideoTrack) return;
            lock (_sync)
            {
                if (_room != room || _state == MeetingState.Disconnected || _videos.ContainsKey(args.Publication.Sid) ||
                    !_subscriptions.ContainsKey(args.Publication.Sid) || _videos.Count >= _maxVideos) return;
                _videos.Add(args.Publication.Sid, new VideoTrackReceiver(args, error =>
                {
                    lock (_sync) if (_room == room) _videoError = error;
                    Changed?.Invoke();
                }));
            }
            Changed?.Invoke();
        };
        room.TrackUnsubscribed += (_, args) => Remove(room, v => v.Sid == args.Publication.Sid);
        room.TrackUnpublished += (_, args) => Remove(room, v => v.Sid == args.Publication.Sid);
        room.Reconnecting += (_, _) => SetState(room, MeetingState.Reconnecting);
        room.Reconnected += (_, _) => SetState(room, MeetingState.Connected);
        room.Disconnected += (_, _) => SetState(room, MeetingState.Disconnected);
        room.DataReceived += (_, data) => DataReceived?.Invoke(new(data.Participant?.Identity, data.Topic, data.Data));
    }

    private void SetState(Room room, MeetingState state)
    {
        lock (_sync)
        {
            if (_room != room || _state == MeetingState.Disconnected) return;
            _state = state;
            if (state == MeetingState.Disconnected)
            {
                Retire(_ => true);
                _subscriptions.Clear(); _paused.Clear(); _speakers.Clear();
                _camera?.Cancel();
                _screen?.Cancel();
                _microphone?.Cancel();
                _speaker?.Cancel();
                ClearAudioReceivers();
            }
        }
        if (state == MeetingState.Connected) ReconcileSubscriptions(room, reapply: true);
        Changed?.Invoke();
    }

    private void Remove(Room room, Func<RemoteVideo, bool> predicate)
    {
        lock (_sync)
        {
            if (_room != room) return;
            Retire(predicate);
        }
        ReconcileSubscriptions(room);
        Changed?.Invoke();
    }

    private void ReconcileSubscriptions(Room room, bool reapply = false)
    {
        ReconcileAudio(room, reapply);
        lock (_sync)
        {
            if (_room != room || _state != MeetingState.Connected) return;
            var available = room.RemoteParticipants.Values.SelectMany(p => p.TrackPublications.Values)
                .OfType<RemoteTrackPublication>().Where(p => p.Kind == global::LiveKit.Proto.TrackKind.KindVideo)
                .ToDictionary(p => p.Sid);
            foreach (var sid in _subscriptions.Keys.Where(sid => !available.ContainsKey(sid)).ToArray())
            {
                _subscriptions.Remove(sid);
                _paused.Remove(sid);
                Retire(video => video.Sid == sid);
            }
            // Presentations take one of the existing receive slots before camera feeds.
            var selected = available.Values.OrderByDescending(IsScreen).ThenByDescending(p => _subscriptions.ContainsKey(p.Sid))
                .Take(_maxVideos).ToDictionary(p => p.Sid);
            foreach (var sid in _subscriptions.Keys.Where(sid => !selected.ContainsKey(sid)).ToArray())
            {
                var previous = _subscriptions[sid];
                _subscriptions.Remove(sid);
                _paused.Remove(sid);
                Retire(video => video.Sid == sid);
                try { previous.SetSubscribed(false); }
                catch (Exception ex) { _videoError = ex.GetType().Name; }
            }
            foreach (var publication in selected.Values)
            {
                if (_subscriptions.TryGetValue(publication.Sid, out var previous))
                {
                    if (!reapply) continue;
                    if (!ReferenceEquals(previous, publication)) Retire(video => video.Sid == publication.Sid);
                }
                else if (_subscriptions.Count >= _maxVideos) continue;
                _subscriptions[publication.Sid] = publication;
                try
                {
                    if (!publication.IsSubscribed) publication.SetSubscribed(true);
                    else if (_paused.Contains(publication.Sid)) publication.SetEnabled(false);
                }
                catch (Exception ex)
                {
                    _subscriptions.Remove(publication.Sid);
                    _videoError = ex.GetType().Name;
                }
            }
        }
    }

    private static bool IsScreen(RemoteTrackPublication publication) =>
        publication.Source == global::LiveKit.Proto.TrackSource.SourceScreenshare;

    public void SetVideoPaused(string sid, bool paused)
    {
        lock (_sync)
        {
            var publication = GetPublication(sid);
            publication.SetEnabled(!paused);
            if (paused) _paused.Add(sid); else _paused.Remove(sid);
        }
        Changed?.Invoke();
    }

    public void SetVideoQuality(string sid, RemoteVideoQuality quality)
    {
        lock (_sync) GetPublication(sid).SetVideoQuality(quality switch
        {
            RemoteVideoQuality.Low => global::LiveKit.Proto.VideoQuality.Low,
            RemoteVideoQuality.Medium => global::LiveKit.Proto.VideoQuality.Medium,
            RemoteVideoQuality.High => global::LiveKit.Proto.VideoQuality.High,
            _ => throw new ArgumentOutOfRangeException(nameof(quality)),
        });
    }

    private RemoteTrackPublication GetPublication(string sid) =>
        _state == MeetingState.Connected && _videos.TryGetValue(sid, out var receiver)
            ? receiver.Publication : throw new InvalidOperationException("The video track is not connected.");

    // Called under _sync. SDK event handlers signal cancellation; they never await the receiver.
    private void Retire(Func<RemoteVideo, bool> predicate)
    {
        _retired.RemoveAll(task => task.IsCompletedSuccessfully);
        foreach (var entry in _videos.Where(pair => predicate(pair.Value.Video)).ToArray())
        {
            _videos.Remove(entry.Key);
            entry.Value.Cancel();
            _retired.Add(entry.Value.ReleaseAsync());
        }
    }

    public Task SendDataAsync(byte[] payload) => Local().PublishDataAsync(payload);

    public Task StartCameraAsync(CameraSettings settings, CancellationToken token) =>
        StartVideoAsync(false, (participant, changed) => new LocalVideoPublisher(participant, settings, changed), token);

    public Task StartScreenAsync(ScreenSettings settings, CancellationToken token) =>
        StartVideoAsync(true, (participant, changed) => new LocalVideoPublisher(participant, settings, changed), token);

    private async Task StartVideoAsync(bool screen, Func<LocalParticipant, Action, LocalVideoPublisher> create, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopVideoCoreAsync(screen).ConfigureAwait(false);
            LocalVideoPublisher publisher;
            lock (_sync)
            {
                if (_state != MeetingState.Connected || _room?.LocalParticipant is not { } participant)
                    throw new InvalidOperationException("请先加入房间。");
                publisher = create(participant, () => Changed?.Invoke());
                if (screen) _screen = publisher; else _camera = publisher;
            }
            try { await publisher.Ready.WaitAsync(token).ConfigureAwait(false); }
            catch { await StopVideoCoreAsync(screen).ConfigureAwait(false); throw; }
            Changed?.Invoke();
        }
        finally { _lifecycle.Release(); }
    }

    public Task StopCameraAsync() => StopVideoAsync(false);
    public Task StopScreenAsync() => StopVideoAsync(true);

    private async Task StopVideoAsync(bool screen)
    {
        lock (_sync) if (screen) _screen?.Cancel();
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopVideoCoreAsync(screen).ConfigureAwait(false); Changed?.Invoke(); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopVideoCoreAsync(bool screen)
    {
        LocalVideoPublisher? publisher;
        lock (_sync)
        {
            if (screen) { publisher = _screen; _screen = null; }
            else { publisher = _camera; _camera = null; }
        }
        if (publisher is not null) await publisher.StopAsync().ConfigureAwait(false);
    }
    public Task<string> PerformRpcAsync(string identity, string method, string payload) =>
        Local().PerformRpcAsync(identity, method, payload, maxRoundTripLatency: null);

    private LocalParticipant Local()
    {
        lock (_sync) return _room?.LocalParticipant ?? throw new InvalidOperationException("Not connected.");
    }

    public async Task DisconnectAsync()
    {
        lock (_sync) _screen?.Cancel();
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task DisconnectCoreAsync()
    {
        await StopAudioCoreAsync(microphone: true).ConfigureAwait(false);
        await StopAudioCoreAsync(microphone: false).ConfigureAwait(false);
        await StopVideoCoreAsync(true).ConfigureAwait(false);
        await StopVideoCoreAsync(false).ConfigureAwait(false);
        Room? room;
        Task[] receivers;
        lock (_sync)
        {
            room = _room;
            if (room is null) return;
            _room = null;
            _state = MeetingState.Disconnected;
            Retire(_ => true);
            _subscriptions.Clear(); _paused.Clear(); _speakers.Clear();
            receivers = _retired.ToArray();
            _retired.Clear();
        }
        Changed?.Invoke();
        try
        {
            await Task.WhenAll(receivers).ConfigureAwait(false);
            await room.DisconnectAsync().ConfigureAwait(false);
        }
        finally { room.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync) _screen?.Cancel();
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }
}

public enum RemoteVideoQuality { Low, Medium, High }
public sealed record VideoTileState(RemoteVideo Video, ParticipantInfo Participant, bool Muted, bool Paused, bool Simulcast, bool Speaking, bool IsScreen);
