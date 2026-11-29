using LingCat.LiveKit.Media;
using LiveKit.Rtc;

namespace LingCat.LiveKit.Rtc;

internal static class AudioFrameAdapter
{
    public static AudioFrameBuffer Adapt(AudioFrame frame) =>
        new(frame.SampleRate, frame.NumChannels, frame.SamplesPerChannel,
            frame.DataArray.AsMemory(0, frame.TotalSamples));
}
