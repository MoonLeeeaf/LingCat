namespace LingCat.LiveKit.Media;

public sealed record AudioFrameBuffer(int SampleRate, int Channels, int SamplesPerChannel, ReadOnlyMemory<short> Samples);
