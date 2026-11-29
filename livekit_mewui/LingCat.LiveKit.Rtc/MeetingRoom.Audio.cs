using LiveKit.Proto;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

public sealed partial class MeetingRoom
{
    private AudioWorker? _microphone, _speaker;
    private AudioReceiver[] _audioReceivers = [];
    private readonly HashSet<string> _audioSubscriptions = [];
    private volatile string? _audioError;
    public string? AudioError => _audioError;
    public bool MicrophoneRunning { get { lock (_sync) return _microphone?.Running == true; } }
    public bool SpeakerRunning { get { lock (_sync) return _speaker?.Running == true; } }

    public Task StartMicrophoneAsync(string? device, bool process, CancellationToken token) =>
        StartAudioAsync(device, microphone: true, process, token);
    public Task StartSpeakerAsync(string? device, CancellationToken token) =>
        StartAudioAsync(device, microphone: false, process: false, token);
    public Task StopMicrophoneAsync() => StopAudioAsync(microphone: true);
    public Task StopSpeakerAsync() => StopAudioAsync(microphone: false);

    private async Task StartAudioAsync(string? device, bool microphone, bool process, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopAudioCoreAsync(microphone).ConfigureAwait(false);
            AudioWorker worker;
            Room room;
            lock (_sync)
            {
                if (_state != Core.MeetingState.Connected || _room is not { LocalParticipant: { } participant } current)
                    throw new InvalidOperationException("请先加入房间。");
                room = current;
                _audioError = null;
                if (microphone) _microphone = worker = new AudioWorker((ready, ct) =>
                    RoomAudio.PublishAsync(participant, device, process, ready, ct), AudioFailed, AudioChanged);
                else _speaker = worker = new AudioWorker((ready, ct) =>
                    RoomAudio.PlayAsync(device, () => Volatile.Read(ref _audioReceivers), ready, ct), AudioFailed, AudioChanged);
            }
            try { await worker.Ready.WaitAsync(token).ConfigureAwait(false); }
            catch { await StopAudioCoreAsync(microphone).ConfigureAwait(false); throw; }
            if (!microphone) ReconcileAudio(room, reapply: true);
            Changed?.Invoke();
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopAudioAsync(bool microphone)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopAudioCoreAsync(microphone).ConfigureAwait(false); Changed?.Invoke(); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopAudioCoreAsync(bool microphone)
    {
        AudioWorker? worker;
        lock (_sync)
        {
            if (microphone) { worker = _microphone; _microphone = null; }
            else
            {
                worker = _speaker; _speaker = null;
                if (_room is { } room) ReconcileAudio(room);
                else ClearAudioReceivers();
            }
        }
        if (worker is not null) await worker.StopAsync().ConfigureAwait(false);
    }

    private void AudioChanged()
    {
        lock (_sync)
            if (_room is { } room) ReconcileAudio(room);
        Changed?.Invoke();
    }

    private void AudioFailed(Exception ex)
    {
        _audioError = ex is IOException ? ex.Message : $"音频失败（{ex.GetType().Name}）。";
        Changed?.Invoke();
    }

    private void ReconcileAudio(Room room, bool reapply = false)
    {
        lock (_sync)
        {
            if (_room != room || _state == Core.MeetingState.Disconnected) return;
            var publications = room.RemoteParticipants.Values.SelectMany(p => p.TrackPublications.Values)
                .OfType<RemoteTrackPublication>().Where(p => p.Kind == TrackKind.KindAudio).ToArray();
            var active = _speaker?.Running == true;
            var next = new List<AudioReceiver>();
            foreach (var publication in publications)
            {
                if (!active)
                {
                    if (_audioSubscriptions.Remove(publication.Sid)) SetAudioSubscription(publication, false);
                    continue;
                }
                if (_state == Core.MeetingState.Connected && (reapply || !_audioSubscriptions.Contains(publication.Sid)))
                {
                    if (SetAudioSubscription(publication, true)) _audioSubscriptions.Add(publication.Sid);
                }
                if (publication.Track is RemoteAudioTrack track)
                {
                    var existing = _audioReceivers.FirstOrDefault(r => ReferenceEquals(r.Track, track));
                    next.Add(existing ?? new AudioReceiver(publication, track, AudioFailed));
                }
            }
            _audioSubscriptions.IntersectWith(publications.Select(p => p.Sid));
            ReplaceAudioReceivers(next.ToArray());
        }
    }

    private bool SetAudioSubscription(RemoteTrackPublication publication, bool enabled)
    {
        try { publication.SetSubscribed(enabled); return true; }
        catch (Exception ex) { AudioFailed(ex); return false; }
    }

    private void ClearAudioReceivers()
    {
        _audioSubscriptions.Clear();
        ReplaceAudioReceivers([]);
    }

    private void ReplaceAudioReceivers(AudioReceiver[] next)
    {
        var previous = _audioReceivers;
        Volatile.Write(ref _audioReceivers, next);
        _retired.RemoveAll(t => t.IsCompletedSuccessfully);
        foreach (var receiver in previous)
            if (!next.Contains(receiver)) _retired.Add(receiver.StopAsync());
    }
}
