using System.Buffers.Binary;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;

namespace MiPlay.Tests;

public sealed class TheaterLiveSurroundTests
{
    private static readonly TheaterChannel[] Stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnablingAndDisablingSurroundFadesAcrossUnevenBlocksWithoutChangingNativeLanes(bool native71)
    {
        var live = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Original);
        var reference = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.All);
        var channels = native71 ? TheaterAudioBlock.Surround71Layout : Stereo;
        var warm = Signal(0, 4_096, channels);
        AssertNativeLanes(warm, live.Process(warm));
        reference.Process(warm);

        live.RequestSurround(1, TheaterSurroundMode.All);
        long first = warm.FrameCount;
        var fadeFrame = 0;
        foreach (var frames in new[] { 257, 611, 809 })
        {
            var raw = Signal(first, frames, channels);
            var expected = reference.Process(raw);
            var actual = live.Process(raw);
            AssertNativeLanes(raw, actual);
            Assert.Equal(raw.FirstSample, actual.FirstSample);
            Assert.Equal(raw.FrameCount, actual.FrameCount);
            Assert.Equal(raw.Discontinuity, actual.Discontinuity);
            for (var frame = 0; frame < frames; frame++, fadeFrame++)
                AssertWetGain(raw, expected, actual, frame,
                    Math.Min(1, fadeFrame / (float)TheaterSurroundProcessor.GainTransitionFrames));
            first += frames;
        }

        live.RequestSurround(1, TheaterSurroundMode.Original);
        fadeFrame = 0;
        foreach (var frames in new[] { 513, 289, 807 })
        {
            var raw = Signal(first, frames, channels);
            var expected = reference.Process(raw);
            var actual = live.Process(raw);
            for (var frame = 0; frame < frames; frame++, fadeFrame++)
                AssertWetGain(raw, expected, actual, frame,
                    Math.Max(0, 1 - fadeFrame / (float)TheaterSurroundProcessor.GainTransitionFrames));
            AssertNativeLanes(raw, actual);
            first += frames;
        }

        var finalRaw = Signal(first, 512, channels);
        var final = live.Process(finalRaw);
        AssertNativeLanes(finalRaw, final);
        Assert.Equal(native71 ? finalRaw.InterleavedSamples : new float[final.FrameCount * 2],
            native71 ? final.InterleavedSamples : RearSamples(final));
    }

    [Fact]
    public void StrengthRequestsRetargetFromTheCurrentGainWithoutRestartingTheFilter()
    {
        var live = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.All);
        var reference = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.All);
        var warm = Signal(0, 4_096, Stereo);
        live.Process(warm);
        reference.Process(warm);

        live.RequestSurround(0, TheaterSurroundMode.All);
        const int firstFadeLength = 480;
        var first = Signal(warm.FrameCount, firstFadeLength, Stereo);
        var expected = reference.Process(first);
        var actual = live.Process(first);
        AssertWetGain(first, expected, actual, 0, 1);
        AssertWetGain(first, expected, actual, firstFadeLength - 1,
            1 - (firstFadeLength - 1) / (float)TheaterSurroundProcessor.GainTransitionFrames);

        live.RequestSurround(.25f, TheaterSurroundMode.StereoOnly);
        var second = Signal(first.FirstSample + first.FrameCount, 1_700, Stereo);
        expected = reference.Process(second);
        actual = live.Process(second);
        const float start = 2f / 3;
        for (var frame = 0; frame < second.FrameCount; frame++)
        {
            var weight = Math.Min(1, frame / (float)TheaterSurroundProcessor.GainTransitionFrames);
            AssertWetGain(second, expected, actual, frame, start + (.25f - start) * weight);
        }
    }

    [Theory]
    [InlineData(TheaterSurroundMode.Automatic)]
    [InlineData(TheaterSurroundMode.StereoOnly)]
    [InlineData(TheaterSurroundMode.Original)]
    public void Native71AndItsSilentLanesRemainNativeAfterLivePolicyChanges(TheaterSurroundMode mode)
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.All);
        scene.Process(Signal(0, 4_096, TheaterAudioBlock.Surround71Layout));
        scene.RequestSurround(1, mode);
        scene.Process(Signal(4_096, TheaterSurroundProcessor.GainTransitionFrames, TheaterAudioBlock.Surround71Layout));
        var raw = Signal(5_536, 512, TheaterAudioBlock.Surround71Layout);
        for (var frame = 0; frame < raw.FrameCount; frame++)
            raw.InterleavedSamples.AsSpan(frame * 8 + 4, 4).Clear();

        var actual = scene.Process(raw);

        Assert.Same(raw.InterleavedSamples, actual.InterleavedSamples);
        Assert.Equal(raw.InterleavedSamples, actual.InterleavedSamples);
    }

    [Fact]
    public void PendingSurroundUpdatesInStandardModeDoNotLeakWetAudioAndAreReadyForCinema()
    {
        var scene = new TheaterPlaybackScene(false, 1, TheaterSurroundMode.Original);
        var reference = new TheaterPlaybackScene(true, .4f, TheaterSurroundMode.All);
        var first = Signal(0, 512, Stereo);
        scene.Process(first);
        reference.Process(first);
        scene.RequestSurround(.4f, TheaterSurroundMode.All);
        var warm = Signal(512, 4_096, Stereo);
        var standard = scene.Process(warm);
        reference.Process(warm);
        Assert.All(RearSamples(standard), sample => Assert.Equal(0, sample));
        Assert.Equal(0, standard.ModeBlend!.GetCinemaWeight(0));

        scene.RequestMode(true);
        var raw = Signal(4_608, TheaterAudioModeBlend.TransitionFrames + 1, Stereo);
        var expected = reference.Process(raw);
        var actual = scene.Process(raw);

        Assert.Equal(raw.FirstSample, actual.FirstSample);
        Assert.Equal(raw.FrameCount, actual.FrameCount);
        Assert.Equal(0, actual.ModeBlend!.GetCinemaWeight(0));
        Assert.Equal(1, actual.ModeBlend.GetCinemaWeight(raw.FrameCount - 1));
        Assert.Equal(expected.InterleavedSamples, actual.ModeBlend.CinemaSamples!);
    }

    [Fact]
    public async Task ConcurrentRequestsPublishStrengthAndModeTogetherWithoutTearing()
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Original);
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            started.Set();
            while (!stop.IsCancellationRequested)
            {
                // Both complete settings are dry. A torn (1, All) pair would generate rear audio.
                scene.RequestSurround(0, TheaterSurroundMode.All);
                scene.RequestSurround(1, TheaterSurroundMode.Original);
            }
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            for (var index = 0; index < 100; index++)
            {
                var raw = Signal(index * 128L, 128, Stereo);
                var actual = scene.Process(raw);
                Assert.Equal(raw.FirstSample, actual.FirstSample);
                Assert.All(RearSamples(actual), sample => Assert.Equal(0, sample));
                await Task.Yield();
            }
        }
        finally { stop.Cancel(); await writer; }
    }

    [Fact]
    public async Task LiveSurroundChangesReachIndependentPcmRoutesWithoutRestartingTheirSharedTimeline()
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Original);
        AudioChannelRoute[] routes = [AudioChannelRoute.TheaterFrontLeft, AudioChannelRoute.TheaterFrontRight,
            AudioChannelRoute.TheaterSurroundLeft, AudioChannelRoute.TheaterSurroundRight];
        var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>
        {
            [routes[0]] = new([TheaterChannel.FrontLeft], [TheaterChannel.FrontLeft]),
            [routes[1]] = new([TheaterChannel.FrontRight], [TheaterChannel.FrontRight]),
            [routes[2]] = new([TheaterChannel.BackLeft], [TheaterChannel.BackLeft]),
            [routes[3]] = new([TheaterChannel.BackRight], [TheaterChannel.BackRight]),
        };
        const long originSample = 10_000;
        ulong? originTime = null;
        var frameIndex = 0;
        var wetLeft = 0;
        var wetRight = 0;
        await foreach (var frame in MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), routes, default, mixes))
        {
            Assert.Equal(originSample + frameIndex * 1_024, frame.FirstSample);
            originTime ??= frame.PresentationTimeMicroseconds;
            Assert.Equal((ulong)(frameIndex * 1_024L * 1_000_000 / 48_000), frame.PresentationTimeMicroseconds - originTime.Value);
            Assert.False(frame.Discontinuity);
            var raw = Signal(frame.FirstSample, 1_024, Stereo);
            for (var sample = 0; sample < 1_024; sample++)
            {
                foreach (var lane in new[] { 0, 1 })
                    Assert.Equal((short)MathF.Round(raw.InterleavedSamples[sample * 2 + lane] * 32_768),
                        ReadMono(frame.Routes[routes[lane]], sample));
                foreach (var lane in new[] { 2, 3 })
                {
                    var rear = ReadMono(frame.Routes[routes[lane]], sample);
                    if (frameIndex is 0 or 6) Assert.Equal(0, rear);
                    if (frameIndex == 3)
                    {
                        if (lane == 2) wetLeft = Math.Max(wetLeft, Math.Abs((int)rear));
                        else wetRight = Math.Max(wetRight, Math.Abs((int)rear));
                    }
                }
            }
            frameIndex++;
        }
        Assert.Equal(7, frameIndex);
        Assert.True(wetLeft > 1_000);
        Assert.True(wetRight > 1_000);

        async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            for (var index = 0; index < 7; index++)
            {
                if (index == 1) scene.RequestSurround(1, TheaterSurroundMode.All);
                if (index == 4) scene.RequestSurround(1, TheaterSurroundMode.Original);
                yield return scene.Process(Signal(originSample + index * 1_024, 1_024, Stereo));
                await Task.Yield();
            }
        }
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1f)]
    public void InvalidStrengthRequestsFadeToDryRatherThanCreatingInvalidSamples(float strength)
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.All);
        scene.Process(Signal(0, 4_096, Stereo));
        scene.RequestSurround(strength, TheaterSurroundMode.All);
        var fade = scene.Process(Signal(4_096, 1_440, Stereo));
        Assert.All(fade.InterleavedSamples, sample => Assert.True(float.IsFinite(sample)));
        var dry = scene.Process(Signal(5_536, 512, Stereo));
        Assert.All(RearSamples(dry), sample => Assert.Equal(0, sample));
    }

    private static TheaterAudioBlock Signal(long firstSample, int frames, IReadOnlyList<TheaterChannel> channels)
    {
        var samples = new float[frames * channels.Count];
        for (var frame = 0; frame < frames; frame++)
        {
            var sample = .2f * MathF.Sin((firstSample + frame) * (500 * MathF.Tau / TheaterAudioBlock.SampleRate));
            for (var lane = 0; lane < channels.Count; lane++)
                samples[frame * channels.Count + lane] = lane switch
                {
                    0 => sample,
                    1 => -sample,
                    _ => .01f * (lane - 2),
                };
        }
        return new(firstSample, channels, samples);
    }

    private static void AssertNativeLanes(TheaterAudioBlock raw, TheaterAudioBlock actual)
    {
        Assert.Same(TheaterAudioBlock.Surround71Layout, actual.Channels);
        for (var frame = 0; frame < raw.FrameCount; frame++)
            for (var lane = 0; lane < raw.Channels.Count; lane++)
                if (lane is not (4 or 5))
                    Assert.Equal(raw.InterleavedSamples[frame * raw.Channels.Count + lane], actual.InterleavedSamples[frame * 8 + lane]);
    }

    private static void AssertWetGain(TheaterAudioBlock raw, TheaterAudioBlock reference, TheaterAudioBlock actual,
        int frame, float weight)
    {
        foreach (var rear in new[] { 4, 5 })
        {
            var native = raw.Channels.Count == 8 ? raw.InterleavedSamples[frame * 8 + rear] : 0;
            var expected = native + (reference.InterleavedSamples[frame * 8 + rear] - native) * weight;
            Assert.InRange(Math.Abs(expected - actual.InterleavedSamples[frame * 8 + rear]), 0, .000001f);
        }
    }

    private static float[] RearSamples(TheaterAudioBlock block) => Enumerable.Range(0, block.FrameCount)
        .SelectMany(frame => block.InterleavedSamples.AsSpan(frame * 8 + 4, 2).ToArray()).ToArray();

    private static short ReadMono(byte[] pcm, int frame)
    {
        var left = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(frame * 4, 2));
        Assert.Equal(left, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(frame * 4 + 2, 2)));
        return left;
    }
}
