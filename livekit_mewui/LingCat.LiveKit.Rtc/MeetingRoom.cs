using LingCat.LiveKit.Core;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

public sealed class MeetingRoom : IMeetingRoom
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly Dictionary<string, VideoTrackReceiver> _videos = [];
    private readonly List<Task> _retired = [];
    private readonly int _maxVideos;
    private Room? _room;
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
    public IReadOnlyList<ParticipantInfo> Participants
    {
        get
        {
            lock (_sync) return _state == MeetingState.Disconnected ? [] :
                _room?.RemoteParticipants.Values.Select(p => new ParticipantInfo(p.Identity, p.Name)).ToArray() ?? [];
        }
    }
    public IReadOnlyList<RemoteVideo> Videos
    {
        get { lock (_sync) return _videos.Values.Select(v => v.Video).ToArray(); }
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
                    new RoomOptions { AutoSubscribe = true, ConnectTimeout = TimeSpan.FromSeconds(15) }, token).ConfigureAwait(false);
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
        room.TrackSubscribed += (_, args) =>
        {
            if (args.Track is not RemoteVideoTrack) return;
            lock (_sync)
            {
                if (_room != room || _state == MeetingState.Disconnected || _videos.ContainsKey(args.Publication.Sid) ||
                    _videos.Count >= _maxVideos) return;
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
            if (state == MeetingState.Disconnected) Retire(_ => true);
        }
        Changed?.Invoke();
    }

    private void Remove(Room room, Func<RemoteVideo, bool> predicate)
    {
        lock (_sync)
        {
            if (_room != room) return;
            Retire(predicate);
        }
        Changed?.Invoke();
    }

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
    public Task<string> PerformRpcAsync(string identity, string method, string payload) =>
        Local().PerformRpcAsync(identity, method, payload, maxRoundTripLatency: null);

    private LocalParticipant Local()
    {
        lock (_sync) return _room?.LocalParticipant ?? throw new InvalidOperationException("Not connected.");
    }

    public async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task DisconnectCoreAsync()
    {
        Room? room;
        Task[] receivers;
        lock (_sync)
        {
            room = _room;
            if (room is null) return;
            _room = null;
            _state = MeetingState.Disconnected;
            Retire(_ => true);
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
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await DisconnectCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }
}
