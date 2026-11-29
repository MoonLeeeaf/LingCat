using LingCat.LiveKit.Media;
using LiveKit.Proto;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

internal sealed class LocalVideoPublisher
{
    private readonly CancellationTokenSource _stop = new();
    public VideoFrameQueue Preview { get; } = new();
    public Task Completion { get; }
    public Task Ready => _ready.Task;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _running;
    public bool Running => _running;

    public LocalVideoPublisher(LocalParticipant participant, CameraSettings settings, Action changed)
        : this(participant, () =>
        {
            var capture = CameraCapture.Start(settings);
            return (capture, capture.ReadFrameAsync);
        }, CameraCapture.Width, CameraCapture.Height, false, changed) { }

    public LocalVideoPublisher(LocalParticipant participant, ScreenSettings settings, Action changed)
        : this(participant, () =>
        {
            var capture = ScreenCapture.Start(settings);
            return (capture, capture.ReadFrameAsync);
        }, ScreenCapture.Width, ScreenCapture.Height, true, changed) { }

    private LocalVideoPublisher(LocalParticipant participant,
        Func<(IAsyncDisposable Capture, Func<Memory<byte>, CancellationToken, Task> Read)> startCapture,
        int width, int height, bool screen, Action changed)
    {
        Completion = Task.Run(async () =>
        {
            var token = _stop.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                var (capture, readFrame) = startCapture();
                await using var ownedCapture = capture;
                var pixels = new byte[width * height * 4];
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(screen ? 90 : 8));
                    try { await readFrame(pixels, timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { throw new IOException(screen ? "屏幕共享未在规定时间内返回画面。" : "摄像头未在规定时间内返回画面。"); }
                }

                using var source = new VideoSource(width, height, isScreencast: screen);
                using var track = LocalVideoTrack.Create(screen ? "Screen" : "Camera", source);
                var publication = await participant.PublishTrackAsync(track,
                    new global::LiveKit.Rtc.TrackPublishOptions
                    {
                        Source = screen ? TrackSource.SourceScreenshare : TrackSource.SourceCamera,
                        Simulcast = !screen,
                        VideoEncoding = screen ? new VideoEncodingOptions { MaxFramerate = ScreenCapture.FramesPerSecond, MaxBitrate = 2_000_000 } : null,
                    }, token).ConfigureAwait(false);
                try
                {
                    var frame = new VideoFrame(width, height, VideoBufferType.Bgra, pixels);
                    var info = new VideoFrameInfo(width, height, width * 4, PackedPixelFormat.Bgra, 0, 0);
                    while (!token.IsCancellationRequested)
                    {
                        // CaptureFrame consumes the input synchronously. Preview owns a separate pooled lease.
                        source.CaptureFrame(frame, metadata: null);
                        Preview.Publish(VideoFrameBuffer.CopyPooled(info, pixels));
                        _running = true;
                        _ready.TrySetResult();
                        await readFrame(pixels, token).ConfigureAwait(false);
                    }
                }
                finally { await participant.UnpublishTrackAsync(publication.Sid).ConfigureAwait(false); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!_ready.TrySetException(ex) && !token.IsCancellationRequested)
                    Error = ex is IOException ? ex.Message : $"{(screen ? "屏幕共享" : "摄像头")}发布失败（{ex.GetType().Name}）。";
            }
            finally
            {
                _ready.TrySetCanceled(token);
                _running = false;
                Preview.TakeLatest()?.Dispose();
                changed();
            }
        });
    }

    public string? Error { get; private set; }
    public void Cancel() => _stop.Cancel();
    public async Task StopAsync()
    {
        Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
