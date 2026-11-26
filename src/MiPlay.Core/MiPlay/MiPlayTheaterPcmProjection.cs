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

    internal static async IAsyncEnumerable<MiPlayTheaterPcmFrame> ProjectAsync(
        IAsyncEnumerable<TheaterAudioBlock> input,
        IReadOnlyCollection<AudioChannelRoute> routes,
        [EnumeratorCancellation] CancellationToken cancellationToken)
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
        Dictionary<AudioChannelRoute, ChannelGain[]>? gains = null;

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
                gains = routes.ToDictionary(route => route, route => GetGains(route, lastChannels, hasCenter));
            }

            discontinuity |= block.Discontinuity;
            for (var offset = 0; offset < block.FrameCount;)
            {
                if (filled == 0) frameStart = block.FirstSample + offset;
                var count = Math.Min(Format.SamplesPerFrame - filled, block.FrameCount - offset);
                foreach (var pair in output)
                {
                    WriteStereoPcm(block.InterleavedSamples, block.Channels.Count, offset, count,
                        gains![pair.Key], pair.Value, filled);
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

    private static void WriteStereoPcm(float[] input, int channels, int sourceOffset, int count,
        ChannelGain[] gains, byte[] output, int destinationOffset)
    {
        for (var frame = 0; frame < count; frame++)
        {
            var source = (sourceOffset + frame) * channels;
            var sample = 0f;
            foreach (var gain in gains)
            {
                var value = input[source + gain.Index];
                if (float.IsFinite(value)) sample += Math.Clamp(value, -1f, 1f) * gain.Gain;
            }
            var pcm = (short)Math.Clamp(MathF.Round(sample * 32_768f), short.MinValue, short.MaxValue);
            var destination = (destinationOffset + frame) * 4;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(destination, 2), pcm);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(destination + 2, 2), pcm);
        }
    }

    private readonly record struct ChannelGain(int Index, float Gain);
}
