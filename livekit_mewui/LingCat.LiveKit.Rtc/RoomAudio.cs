using System.Threading.Channels;
using LingCat.LiveKit.Media;
using LiveKit.Proto;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

internal static class RoomAudio
{
    public const int Rate = 48000, Samples = Rate / 100, Bytes = Samples * sizeof(short);

    public static async Task PublishAsync(LocalParticipant participant, string? device, bool process,
        Action ready, CancellationToken token)
    {
        using var capture = new AudioCapture(device);
        using var source = new AudioSource(Rate, 1, queueSizeMs: 40);
        using var track = LocalAudioTrack.Create("Microphone", source);
        using var apm = process ? new AudioProcessingModule(noiseSuppression: true, autoGainControl: true) : null;
        var pcm = new short[Samples];
        var frame = new AudioFrame(pcm, Rate, 1, Samples);
        await capture.ReadAsync(pcm, token).ConfigureAwait(false);
        var publication = await participant.PublishTrackAsync(track,
            new global::LiveKit.Rtc.TrackPublishOptions { Source = TrackSource.SourceMicrophone }, token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                apm?.ProcessStream(frame);
                await source.CaptureFrameAsync(frame, token).ConfigureAwait(false);
                ready();
                await capture.ReadAsync(pcm, token).ConfigureAwait(false);
            }
        }
        finally { await participant.UnpublishTrackAsync(publication.Sid).ConfigureAwait(false); }
    }

    public static async Task PlayAsync(string? device, Func<AudioReceiver[]> tracks, Action ready, CancellationToken token)
    {
        using var playback = new AudioPlayback(device);
        var pcm = new short[Samples];
        var accum = new int[Samples];
        ready();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (playback.QueuedBytes <= 2 * Bytes)
            {
                Array.Clear(accum);
                foreach (var track in tracks()) track.MixInto(accum);
                for (var i = 0; i < Samples; i++) pcm[i] = (short)Math.Clamp(accum[i], short.MinValue, short.MaxValue);
                playback.Write(pcm);
            }
            else await Task.Delay(3, token).ConfigureAwait(false);
        }
    }
}

internal sealed class AudioReceiver
{
    private readonly Channel<short[]> _frames = Channel.CreateBounded<short[]>(
        new BoundedChannelOptions(6) { FullMode = BoundedChannelFullMode.DropOldest, SingleWriter = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _task;
    public RemoteTrackPublication Publication { get; }
    public Track Track { get; }

    public AudioReceiver(RemoteTrackPublication publication, RemoteAudioTrack track, Action<Exception> failed)
    {
        Publication = publication;
        Track = track;
        _task = Task.Run(async () =>
        {
            try
            {
                using var stream = new AudioStream(track, sampleRate: RoomAudio.Rate, frameSizeMs: 10, capacity: 6);
                await foreach (var e in stream.WithCancellation(_stop.Token).ConfigureAwait(false))
                    if (e.Frame is { SamplesPerChannel: RoomAudio.Samples, NumChannels: 1, SampleRate: RoomAudio.Rate })
                        _frames.Writer.TryWrite(e.Frame.DataArray);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { failed(ex); }
        });
    }

    public void MixInto(int[] accum)
    {
        if (_stop.IsCancellationRequested || !_frames.Reader.TryRead(out var frame) || Publication.IsMuted) return;
        for (var i = 0; i < accum.Length; i++) accum[i] += frame[i];
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        try { await _task.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}

internal sealed class AudioWorker
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _task;
    private volatile bool _running;
    public bool Running => _running;
    public Task Ready => _ready.Task;
    public AudioWorker(Func<Action, CancellationToken, Task> work, Action<Exception> failed, Action changed)
    {
        _task = Task.Run(async () =>
        {
            var token = _stop.Token;
            try { await work(() => { _running = true; _ready.TrySetResult(); }, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!_ready.TrySetException(ex) && !token.IsCancellationRequested) failed(ex); }
            finally { _running = false; _ready.TrySetCanceled(token); changed(); }
        });
    }

    public void Cancel() => _stop.Cancel();
    public async Task StopAsync()
    {
        Cancel();
        try { await _task.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
