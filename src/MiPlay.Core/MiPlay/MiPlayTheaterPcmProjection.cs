using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using DLNACast.Core.Audio;
using MiPlay.Core.Audio;

namespace DLNACast.Core.MiPlay;

internal readonly record struct MiPlayTheaterPcmFrame(
    long FirstSample, ulong PresentationTimeMicroseconds, bool Discontinuity,
    IReadOnlyDictionary<AudioChannelRoute, byte[]> Routes);

internal static class MiPlayTheaterPcmProjection
{
    private const float FoldGain = 0.70710678f;
    private static readonly PcmFrameFormat Format = PcmFrameFormat.MiPlayAac;
    private delegate void StereoProjection(TheaterAudioBlock block, int frameIndex, out float left, out float right);

    internal static async IAsyncEnumerable<MiPlayTheaterPcmFrame> ProjectAsync(
        IAsyncEnumerable<TheaterAudioBlock> input,
        IReadOnlyCollection<AudioChannelRoute> routes,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix>? mixes = null)
    {
        var output = routes.ToDictionary(route => route, _ => new byte[Format.BytesPerFrame]);
        var hasCenter = routes.Contains(AudioChannelRoute.TheaterFrontCenter);
        long? expectedSample = null;
        long originSample = 0;
        ulong originTime = 0;
        long frameStart = 0;
        var filled = 0;
        var discontinuity = false;
        TheaterChannel[]? lastChannels = null;
        Dictionary<AudioChannelRoute, StereoProjection>? projections = null;

        await foreach (var block in input.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (block.FirstSample < 0 || block.Channels.Count == 0 || block.InterleavedSamples.Length == 0 ||
                block.InterleavedSamples.Length % block.Channels.Count != 0)
                throw new InvalidDataException("无效的影院 PCM 音频块。");
            if (expectedSample is { } next && block.FirstSample != next)
                throw new InvalidDataException($"影院 PCM 时间轴不连续，期望样本 {next}，实际为 {block.FirstSample}。");
            if (expectedSample is null)
            {
                originSample = block.FirstSample;
                originTime = PcmPresentationTimestamp.GetElapsedRealtimeNanoseconds() / 1_000;
            }
            expectedSample = checked(block.FirstSample + block.FrameCount);
            if (lastChannels is null || !lastChannels.SequenceEqual(block.Channels))
            {
                lastChannels = block.Channels.ToArray();
                if (lastChannels.Distinct().Count() != lastChannels.Length)
                    throw new InvalidDataException("影院 PCM 声道布局包含重复声道。");
                projections = routes.ToDictionary(route => route, route =>
                    CreateProjection(route, lastChannels, hasCenter, mixes?.GetValueOrDefault(route)));
            }

            discontinuity |= block.Discontinuity;
            for (var offset = 0; offset < block.FrameCount;)
            {
                if (filled == 0) frameStart = block.FirstSample + offset;
                var count = Math.Min(Format.SamplesPerFrame - filled, block.FrameCount - offset);
                foreach (var pair in output)
                {
                    WriteStereoPcm(block, offset, count,
                        projections![pair.Key], pair.Value, filled);
                }
                offset += count;
                filled += count;
                if (filled != Format.SamplesPerFrame) continue;

                var elapsed = checked((ulong)((UInt128)(ulong)(frameStart - originSample) * 1_000_000 / (uint)Format.SampleRate));
                yield return new(frameStart, checked(originTime + elapsed), discontinuity, output);
                filled = 0;
                discontinuity = false;
            }
        }
    }

    private static StereoProjection CreateProjection(AudioChannelRoute route, TheaterChannel[] layout,
        bool hasCenter, TheaterStereoMix? mix)
    {
        if (mix is not null) return new TheaterStereoMixer(mix, layout).Mix;
        var gains = GetGains(route, layout, hasCenter);
        return (TheaterAudioBlock block, int frameIndex, out float left, out float right) =>
        {
            var sourceOffset = frameIndex * layout.Length;
            var blend = block.ModeBlend;
            var primary = MixRole(block.InterleavedSamples, sourceOffset, gains);
            if (blend is null)
            {
                left = right = primary;
                return;
            }

            var weight = blend.GetCinemaWeight(frameIndex);
            var standardValue = primary * blend.GetStandardGain(frameIndex);
            var cinemaValue = blend.CinemaSamples is { } cinema ? MixRole(cinema, sourceOffset, gains) : primary;
            left = right = weight == 1 ? cinemaValue : standardValue + (cinemaValue - standardValue) * weight;
        };
    }

    private static float MixRole(float[] samples, int offset, ChannelGain[] gains)
    {
        var mono = 0f;
        foreach (var gain in gains)
        {
            var value = samples[offset + gain.Index];
            if (float.IsFinite(value)) mono += Math.Clamp(value, -1f, 1f) * gain.Gain;
        }
        return mono;
    }

    private static ChannelGain[] GetGains(AudioChannelRoute route, TheaterChannel[] layout, bool hasCenter)
    {
        (TheaterChannel Channel, float Gain)[] inputs = route switch
        {
            AudioChannelRoute.TheaterFrontLeft => FrontGains(TheaterChannel.FrontLeft, hasCenter),
            AudioChannelRoute.TheaterFrontRight => FrontGains(TheaterChannel.FrontRight, hasCenter),
            AudioChannelRoute.TheaterFrontCenter => [(TheaterChannel.FrontCenter, 1f)],
            AudioChannelRoute.TheaterLowFrequency => [(TheaterChannel.LowFrequency, 1f)],
            AudioChannelRoute.TheaterSurroundLeft => [(TheaterChannel.SideLeft, 1f), (TheaterChannel.BackLeft, 1f), (TheaterChannel.BackCenter, FoldGain)],
            AudioChannelRoute.TheaterSurroundRight => [(TheaterChannel.SideRight, 1f), (TheaterChannel.BackRight, 1f), (TheaterChannel.BackCenter, FoldGain)],
            AudioChannelRoute.TheaterSurroundMono => [(TheaterChannel.SideLeft, 1f), (TheaterChannel.SideRight, 1f),
                (TheaterChannel.BackLeft, 1f), (TheaterChannel.BackRight, 1f), (TheaterChannel.BackCenter, 1f)],
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, "Unknown theater audio route."),
        };
        var present = inputs.Select(input => new ChannelGain(Array.IndexOf(layout, input.Channel), input.Gain))
            .Where(input => input.Index >= 0).ToArray();
        var headroom = Math.Max(1f, present.Sum(input => input.Gain));
        return present.Select(input => input with { Gain = input.Gain / headroom }).ToArray();
    }

    private static (TheaterChannel Channel, float Gain)[] FrontGains(TheaterChannel front, bool hasCenter) =>
        hasCenter ? [(front, 1f)] : [(front, 1f), (TheaterChannel.FrontCenter, FoldGain)];

    private static void WriteStereoPcm(TheaterAudioBlock block, int sourceOffset, int count,
        StereoProjection projection, byte[] output, int destinationOffset)
    {
        for (var frame = 0; frame < count; frame++)
        {
            projection(block, sourceOffset + frame, out var left, out var right);
            var destination = (destinationOffset + frame) * 4;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(destination, 2), ToPcm(left));
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(destination + 2, 2), ToPcm(right));
        }
    }

    private static short ToPcm(float sample) => float.IsFinite(sample)
        ? (short)Math.Clamp(MathF.Round(sample * 32_768f), short.MinValue, short.MaxValue)
        : (short)0;

    private readonly record struct ChannelGain(int Index, float Gain);
}
