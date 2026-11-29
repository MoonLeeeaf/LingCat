using LingCat.LiveKit.Media;
using LiveKit.Proto;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

public sealed record RemoteVideo(string Sid, string ParticipantIdentity, string Name, VideoFrameQueue Frames);

internal sealed class VideoTrackReceiver
{
    private readonly CancellationTokenSource _stop = new();
    public RemoteVideo Video { get; }
    public RemoteTrackPublication Publication { get; }
    public Task Completion { get; }

    public VideoTrackReceiver(TrackSubscribedEventArgs args, Action<string> failed)
    {
        Publication = args.Publication;
        Video = new(args.Publication.Sid, args.Participant.Identity, args.Publication.Name, new());
        Completion = Task.Run(async () =>
        {
            try
            {
                if (_stop.IsCancellationRequested) return;
                // The SDK normalizes strides and converts native planar formats before copying them.
                using var stream = new VideoStream(args.Track, VideoBufferType.Bgra, capacity: 1);
                await foreach (var frame in stream.WithCancellation(_stop.Token).ConfigureAwait(false))
                    Video.Frames.Publish(VideoFrameAdapter.Adapt(frame));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { failed(ex.GetType().Name); }
        });
    }

    public void Cancel() => _stop.Cancel();
    public async Task ReleaseAsync()
    {
        try { await Completion.ConfigureAwait(false); }
        finally { Video.Frames.TakeLatest()?.Dispose(); _stop.Dispose(); }
    }
}

internal static class VideoFrameAdapter
{
    public static VideoFrameBuffer Adapt(VideoFrameEvent received)
    {
        var frame = received.Frame;
        // Normally already BGRA because we request it at stream creation. The SDK's converter
        // handles each source plane and its stride if a different format reaches this boundary.
        if (frame.Type is not (VideoBufferType.Bgra or VideoBufferType.Rgba)) frame = frame.Convert(VideoBufferType.Bgra);
        return new(new(frame.Width, frame.Height, VideoFrame.GetStride(frame.Type, frame.Width),
            frame.Type == VideoBufferType.Bgra ? PackedPixelFormat.Bgra : PackedPixelFormat.Rgba,
            (int)received.Rotation * 90, received.TimestampUs), frame.DataBytes);
    }
}
