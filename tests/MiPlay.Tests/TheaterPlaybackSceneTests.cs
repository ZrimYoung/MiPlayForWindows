using System.Buffers.Binary;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;
using static MiPlay.Core.Audio.TheaterChannel;

namespace MiPlay.Tests;

public sealed class TheaterPlaybackSceneTests
{
    private const int FadeFrames = TheaterAudioBlock.SampleRate * 300 / 1_000;
    private static readonly float MinusSixDb = (float)Math.Pow(10, -6d / 20);
    private static readonly TheaterChannel[] Layout =
        [FrontCenter, FrontRight, FrontLeft, LowFrequency];
    private static readonly float[] Source = [.8f, .25f, -.5f, 0];
    private static readonly TheaterStereoMix BothModes = TheaterStereoMix.DefaultStereo with
    {
        CinemaMix = new([FrontCenter], [LowFrequency]),
    };

    [Fact]
    public void OneFadeCrossesUnevenCaptureBlocksWithoutChangingTheirSampleTimeline()
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        const long firstSample = 10_000;
        var original = scene.Process(Block(firstSample, 257, false));
        var mixer = new TheaterStereoMixer(BothModes, original.Channels);
        var standard = ReadFrame(mixer, original, 0);
        Assert.Equal(-.5f + .8f * .70710678f, standard.Left, 6);
        Assert.Equal(.25f + .8f * .70710678f, standard.Right, 6);

        scene.RequestMode(true);
        long nextSample = firstSample + original.FrameCount;
        List<(float Left, float Right)> rendered = [];
        foreach (var length in new[] { 427, 613, 480, FadeFrames - 1_500 })
        {
            var raw = Block(nextSample, length, discontinuity: length == 613);
            var block = scene.Process(raw);

            Assert.Equal(raw.FirstSample, block.FirstSample);
            Assert.Equal(raw.FrameCount, block.FrameCount);
            Assert.Equal(raw.Discontinuity, block.Discontinuity);
            for (var frame = 0; frame < length; frame++) rendered.Add(ReadFrame(mixer, block, frame));
            nextSample += length;
        }

        Assert.Equal(standard, rendered[0]);
        Assert.Equal((.8f, 0f), rendered[FadeFrames]);
        Assert.Equal((.8f, 0f), rendered[^1]);
        // Smoothstep reaches 5/32, 1/2 and 27/32 at the quarter points.
        Assert.Equal(standard.Right * (27f / 32), rendered[FadeFrames / 4].Right, 6);
        Assert.Equal((standard.Left + .8f) / 2, rendered[FadeFrames / 2].Left, 6);
        Assert.Equal(standard.Right * (5f / 32), rendered[3 * FadeFrames / 4].Right, 6);
        for (var i = 1; i < rendered.Count; i++)
        {
            Assert.InRange(rendered[i].Left - rendered[i - 1].Left, 0, .0001f);
            Assert.InRange(rendered[i - 1].Right - rendered[i].Right, 0, .0001f);
        }
    }

    [Fact]
    public void ASecondModeRequestReversesTheFadeFromItsCurrentLevel()
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        var original = scene.Process(Block(0, 10, false));
        var mixer = new TheaterStereoMixer(BothModes, original.Channels);
        var standard = ReadFrame(mixer, original, 0);

        scene.RequestMode(true);
        var forward = scene.Process(Block(10, FadeFrames / 2, false));
        var beforeReversing = ReadFrame(mixer, forward, forward.FrameCount - 1);
        Assert.InRange(beforeReversing.Left, standard.Left + .2f, .7f);

        scene.RequestMode(false);
        var reverse = scene.Process(Block(forward.FirstSample + forward.FrameCount, 210, false));
        var reversedStart = ReadFrame(mixer, reverse, 0);
        var reversedEnd = ReadFrame(mixer, reverse, reverse.FrameCount - 1);
        AssertAdjacent(beforeReversing, reversedStart);
        Assert.True(reversedEnd.Left < reversedStart.Left);

        scene.RequestMode(true);
        var forwardAgain = scene.Process(Block(reverse.FirstSample + reverse.FrameCount, FadeFrames, false));
        var finalStart = ReadFrame(mixer, forwardAgain, 0);
        AssertAdjacent(reversedEnd, finalStart);
        Assert.Equal((.8f, 0f), ReadFrame(mixer, forwardAgain, forwardAgain.FrameCount - 1));
    }

    [Fact]
    public void FrontOnly71PreservesCinemaRolesAcrossFiveOutputGroupsAndTrimsOnlyStandard()
    {
        // Test role selection and standard trim independently of adaptive ambience.
        var layout = TheaterAudioBlock.Surround71Layout;
        var scene = new TheaterPlaybackScene(false, .5f, TheaterSurroundMode.Original, -6);
        var downmix = TheaterStereoMix.DefaultStereo;
        (TheaterStereoMix Cinema, bool PlaysFronts)[] groups =
        [
            (new([FrontCenter, LowFrequency, BackLeft], [FrontCenter, LowFrequency, BackRight]), false),
            (new([FrontCenter, LowFrequency, BackLeft, SideLeft], [FrontCenter, LowFrequency, BackRight, SideRight]), false),
            (new([FrontLeft, FrontCenter, LowFrequency], [FrontRight, FrontCenter, LowFrequency]), true),
            (new([FrontCenter, LowFrequency, SideLeft], [FrontCenter, LowFrequency, SideRight]), false),
            (downmix, true)
        ];
        var samples = new float[(FadeFrames + 1) * layout.Count];
        for (var offset = 0; offset < samples.Length; offset += layout.Count)
        {
            samples[offset] = .5f;
            samples[offset + 1] = -.25f;
        }

        var standard = scene.Process(new(0, layout, samples));
        scene.RequestMode(true);
        var transition = scene.Process(new(standard.FrameCount, layout, samples));
        scene.RequestStandardGain(-12);
        var cinema = scene.Process(new(2 * standard.FrameCount, layout, samples));
        scene.RequestMode(false);
        var back = scene.Process(new(3 * standard.FrameCount, layout, samples));
        foreach (var (mix, playsFronts) in groups)
        {
            var mixer = new TheaterStereoMixer(downmix with { CinemaMix = mix }, layout);
            var roleGain = playsFronts ? 1f : 0f;
            AssertFronts(standard, 0, MinusSixDb);
            AssertFronts(transition, 0, MinusSixDb);
            AssertFronts(transition, FadeFrames / 2, (MinusSixDb + roleGain) / 2);
            AssertFronts(transition, FadeFrames, roleGain);
            AssertFronts(cinema, 1_200, roleGain);
            AssertFronts(back, 0, roleGain);
            AssertFronts(back, FadeFrames, (float)Math.Pow(10, -12d / 20));

            void AssertFronts(TheaterAudioBlock block, int index, float gain)
            {
                var (left, right) = ReadFrame(mixer, block, index);
                Assert.Equal(.5f * gain, left, 6);
                Assert.Equal(-.25f * gain, right, 6);
            }
        }
    }

    [Fact]
    public void LiveStandardTrimRetargetsAcrossBlocksWithoutAJumpOrChangingStereoBalance()
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        var first = scene.Process(Block(0, 257, false));
        var mixer = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo, first.Channels);
        var full = ReadFrame(mixer, first, 0);
        scene.RequestStandardGain(-6);
        var attenuating = scene.Process(Block(257, 480, false));
        scene.RequestStandardGain(0);
        var reversing = scene.Process(Block(737, 601, false));
        var tail = scene.Process(Block(1_338, 1_801, false));

        Assert.Equal(full, ReadFrame(mixer, attenuating, 0));
        AssertAdjacent(ReadFrame(mixer, attenuating, 479), ReadFrame(mixer, reversing, 0));
        AssertAdjacent(ReadFrame(mixer, reversing, 600), ReadFrame(mixer, tail, 0));
        // Reverse 10 ms into the first 50 ms ramp, then restore at the end of the second ramp.
        var reversalGain = 1 + (MinusSixDb - 1) * .2f;
        var reversed = ReadFrame(mixer, reversing, 0);
        Assert.Equal(full.Left * reversalGain, reversed.Left, 6);
        Assert.Equal(full.Right * reversalGain, reversed.Right, 6);
        Assert.InRange(ReadFrame(mixer, tail, 1_798).Right, reversed.Right, full.Right - .00001f);
        Assert.Equal(full, ReadFrame(mixer, tail, 1_799));
        Assert.Equal(full, ReadFrame(mixer, tail, 1_800));
    }

    [Theory]
    [InlineData(-24, -12)]
    [InlineData(-6, -6)]
    [InlineData(6, 0)]
    [InlineData(double.NaN, 0)]
    public void StandardTrimIsBoundedAndFollowsLinkedOverloadProtection(double requested, double db)
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original, requested);
        var block = scene.Process(new(0, Layout, [1, 0, 1, 0]));
        var mixer = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo, block.Channels);
        var gain = (float)Math.Pow(10, db / 20);
        var (left, right) = ReadFrame(mixer, block, 0);
        Assert.Equal(gain, left, 6);
        Assert.Equal(.70710678f / (1 + .70710678f) * gain, right, 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-6)]
    public async Task ExistingStereoPairRoutesReceiveTheSameFadeAndKeepTheirOwnSides(double standardGainDb)
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original, standardGainDb);
        var gain = (float)Math.Pow(10, standardGainDb / 20);
        var leftRoute = AudioChannelRoutes.TheaterMixRoute(0);
        var rightRoute = AudioChannelRoutes.TheaterMixRoute(1);
        const AudioChannelRoute fixedCenter = AudioChannelRoute.TheaterFrontCenter;
        var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>
        {
            [leftRoute] = BothModes with { DownmixSide = -1, CinemaMix = BothModes.CinemaMix! with { DownmixSide = -1 } },
            [rightRoute] = BothModes with { DownmixSide = 1, CinemaMix = BothModes.CinemaMix! with { DownmixSide = 1 } },
        };
        await using var frames = MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), [leftRoute, rightRoute, fixedCenter], default, mixes)
            .GetAsyncEnumerator();

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(0, frames.Current.FirstSample);
        var firstPresentation = frames.Current.PresentationTimeMicroseconds;
        var standardLeft = ReadMono(frames.Current.Routes[leftRoute], 0);
        var standardRight = ReadMono(frames.Current.Routes[rightRoute], 0);
        Assert.Equal(ToPcm((-.5f + .8f * .70710678f) * gain), standardLeft);
        Assert.Equal(ToPcm((.25f + .8f * .70710678f) * gain), standardRight);
        Assert.Equal(ToPcm(.8f * gain), ReadMono(frames.Current.Routes[fixedCenter], 0));

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(1_024, frames.Current.FirstSample);
        Assert.Equal(21_333UL, frames.Current.PresentationTimeMicroseconds - firstPresentation);
        Assert.Equal(standardLeft, ReadMono(frames.Current.Routes[leftRoute], 0));
        Assert.Equal(standardRight, ReadMono(frames.Current.Routes[rightRoute], 0));
        var lastTransitionLeft = ReadMono(frames.Current.Routes[leftRoute], 1_023);
        var lastTransitionRight = ReadMono(frames.Current.Routes[rightRoute], 1_023);

        for (var index = 2; index <= 1 + FadeFrames / 1_024; index++)
        {
            Assert.True(await frames.MoveNextAsync());
            Assert.Equal(index * 1_024L, frames.Current.FirstSample);
            Assert.Equal((ulong)index * 1_024 * 1_000_000 / 48_000, frames.Current.PresentationTimeMicroseconds - firstPresentation);
            Assert.InRange(ReadMono(frames.Current.Routes[leftRoute], 0) - lastTransitionLeft, 0, 4);
            Assert.InRange(lastTransitionRight - ReadMono(frames.Current.Routes[rightRoute], 0), 0, 4);
            lastTransitionLeft = ReadMono(frames.Current.Routes[leftRoute], 1_023);
            lastTransitionRight = ReadMono(frames.Current.Routes[rightRoute], 1_023);
        }
        Assert.Equal(ToPcm(.8f), lastTransitionLeft);
        Assert.Equal(0, lastTransitionRight);
        Assert.Equal(ToPcm(.8f), ReadMono(frames.Current.Routes[fixedCenter], 1_023));

        async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            yield return scene.Process(Block(0, 1_024, false));
            scene.RequestMode(true);
            await Task.Yield();
            yield return scene.Process(Block(1_024, 427, false));
            yield return scene.Process(Block(1_451, 613, false));
            yield return scene.Process(Block(2_064, 1_008, false));
            for (var start = 3_072; start < 1_024 + FadeFrames; start += 1_024)
                yield return scene.Process(Block(start, 1_024, false));
        }
    }

    private static TheaterAudioBlock Block(long firstSample, int frames, bool discontinuity) =>
        new(firstSample, Layout, Enumerable.Range(0, frames).SelectMany(_ => Source).ToArray(), discontinuity);

    private static (float Left, float Right) ReadFrame(TheaterStereoMixer mixer, TheaterAudioBlock block, int frame)
    {
        mixer.Mix(block, frame, out var left, out var right);
        return (left, right);
    }

    private static void AssertAdjacent((float Left, float Right) previous, (float Left, float Right) next)
    {
        Assert.InRange(Math.Abs(next.Left - previous.Left), 0, .0015f);
        Assert.InRange(Math.Abs(next.Right - previous.Right), 0, .0015f);
    }

    private static short ReadMono(byte[] packet, int index)
    {
        var left = BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(index * 4, 2));
        Assert.Equal(left, BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(index * 4 + 2, 2)));
        return left;
    }

    private static short ToPcm(float sample) => (short)MathF.Round(sample * 32_768f);
}
