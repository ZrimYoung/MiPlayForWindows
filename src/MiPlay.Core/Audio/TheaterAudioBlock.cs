namespace MiPlay.Core.Audio;

public enum TheaterChannel
{
    FrontLeft,
    FrontRight,
    FrontCenter,
    LowFrequency,
    BackLeft,
    BackRight,
    SideLeft,
    SideRight,
    BackCenter
}

public sealed record TheaterAudioBlock(
    long FirstSample, IReadOnlyList<TheaterChannel> Channels, float[] InterleavedSamples, bool Discontinuity = false)
{
    public const int SampleRate = 48_000;
    public int FrameCount => InterleavedSamples.Length / Channels.Count;
}

/// <summary>Preserves native channels or derives one adjustable ambience signal from stereo.</summary>
public sealed class TheaterSurroundProcessor
{
    private static readonly IReadOnlyList<TheaterChannel> SurroundLayout = Array.AsReadOnly(new[]
    {
        TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.BackCenter
    });
    private readonly float gain;
    private float lowFrequency;
    private float highFrequency;

    public TheaterSurroundProcessor(float strength) => gain = .5f * Math.Clamp(strength, 0, 1);

    public TheaterAudioBlock Process(TheaterAudioBlock input)
    {
        if (gain == 0) return input;
        var left = Find(input.Channels, TheaterChannel.FrontLeft);
        var right = Find(input.Channels, TheaterChannel.FrontRight);
        if (left < 0 || right < 0) return input;
        if (input.Discontinuity) lowFrequency = highFrequency = 0;

        var result = new float[input.FrameCount * SurroundLayout.Count];
        for (var i = 0; i < input.FrameCount; i++)
        {
            var frontLeft = input.InterleavedSamples[i * input.Channels.Count + left];
            var frontRight = input.InterleavedSamples[i * input.Channels.Count + right];
            var difference = frontLeft - frontRight;
            // Smooth high-pass near 150 Hz and low-pass near 7 kHz for the rear.
            lowFrequency += .01944f * (difference - lowFrequency);
            highFrequency += .6005f * (difference - lowFrequency - highFrequency);
            result[i * 3] = frontLeft;
            result[i * 3 + 1] = frontRight;
            result[i * 3 + 2] = Math.Clamp(highFrequency * gain, -1f, 1f);
        }
        return new(input.FirstSample, SurroundLayout, result, input.Discontinuity);
    }

    private static int Find(IReadOnlyList<TheaterChannel> channels, TheaterChannel channel)
    {
        for (var i = 0; i < channels.Count; i++)
            if (channels[i] == channel) return i;
        return -1;
    }
}
