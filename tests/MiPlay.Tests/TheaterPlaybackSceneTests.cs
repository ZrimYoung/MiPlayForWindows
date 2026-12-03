using System.Buffers.Binary;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;

namespace MiPlay.Tests;

public sealed class TheaterPlaybackSceneTests
{
    private static readonly TheaterChannel[] Layout =
        [TheaterChannel.FrontCenter, TheaterChannel.FrontRight, TheaterChannel.FrontLeft, TheaterChannel.LowFrequency];
    private static readonly float[] Source = [.8f, .25f, -.5f, 0];
    private static readonly TheaterStereoMix BothModes = TheaterStereoMix.DefaultStereo with
    {
        CinemaMix = new([TheaterChannel.FrontCenter], [TheaterChannel.LowFrequency]),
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
        foreach (var length in new[] { 427, 613, 480 })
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
        Assert.Equal((.8f, 0f), rendered[1_440]);
        Assert.Equal((.8f, 0f), rendered[^1]);
        Assert.InRange(rendered[720].Left, .25f, .65f);
        Assert.InRange(rendered[720].Right, .20f, .65f);
        for (var i = 1; i < rendered.Count; i++)
        {
            Assert.InRange(rendered[i].Left - rendered[i - 1].Left, 0, .0015f);
            Assert.InRange(rendered[i - 1].Right - rendered[i].Right, 0, .0015f);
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
        var forward = scene.Process(Block(10, 711, false));
        var beforeReversing = ReadFrame(mixer, forward, forward.FrameCount - 1);
        Assert.InRange(beforeReversing.Left, standard.Left + .2f, .7f);

        scene.RequestMode(false);
        var reverse = scene.Process(Block(721, 210, false));
        var reversedStart = ReadFrame(mixer, reverse, 0);
        var reversedEnd = ReadFrame(mixer, reverse, reverse.FrameCount - 1);
        AssertAdjacent(beforeReversing, reversedStart);
        Assert.True(reversedEnd.Left < reversedStart.Left);

        scene.RequestMode(true);
        var forwardAgain = scene.Process(Block(931, 1_550, false));
        var finalStart = ReadFrame(mixer, forwardAgain, 0);
        AssertAdjacent(reversedEnd, finalStart);
        Assert.Equal((.8f, 0f), ReadFrame(mixer, forwardAgain, forwardAgain.FrameCount - 1));
    }

    [Fact]
    public async Task ExistingStereoPairRoutesReceiveTheSameFadeAndKeepTheirOwnSides()
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        var leftRoute = AudioChannelRoutes.TheaterMixRoute(0);
        var rightRoute = AudioChannelRoutes.TheaterMixRoute(1);
        var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>
        {
            [leftRoute] = BothModes with { DownmixSide = -1, CinemaMix = BothModes.CinemaMix! with { DownmixSide = -1 } },
            [rightRoute] = BothModes with { DownmixSide = 1, CinemaMix = BothModes.CinemaMix! with { DownmixSide = 1 } },
        };
        await using var frames = MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), [leftRoute, rightRoute], default, mixes)
            .GetAsyncEnumerator();

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(0, frames.Current.FirstSample);
        var firstPresentation = frames.Current.PresentationTimeMicroseconds;
        var standardLeft = ReadMono(frames.Current.Routes[leftRoute], 0);
        var standardRight = ReadMono(frames.Current.Routes[rightRoute], 0);
        Assert.Equal(ToPcm(-.5f + .8f * .70710678f), standardLeft);
        Assert.Equal(ToPcm(.25f + .8f * .70710678f), standardRight);

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(1_024, frames.Current.FirstSample);
        Assert.Equal(21_333UL, frames.Current.PresentationTimeMicroseconds - firstPresentation);
        Assert.Equal(standardLeft, ReadMono(frames.Current.Routes[leftRoute], 0));
        Assert.Equal(standardRight, ReadMono(frames.Current.Routes[rightRoute], 0));
        var lastTransitionLeft = ReadMono(frames.Current.Routes[leftRoute], 1_023);
        var lastTransitionRight = ReadMono(frames.Current.Routes[rightRoute], 1_023);

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(2_048, frames.Current.FirstSample);
        Assert.Equal(42_666UL, frames.Current.PresentationTimeMicroseconds - firstPresentation);
        Assert.InRange(ReadMono(frames.Current.Routes[leftRoute], 0) - lastTransitionLeft, 0, 50);
        Assert.InRange(lastTransitionRight - ReadMono(frames.Current.Routes[rightRoute], 0), 0, 50);
        Assert.Equal(ToPcm(.8f), ReadMono(frames.Current.Routes[leftRoute], 1_023));
        Assert.Equal(0, ReadMono(frames.Current.Routes[rightRoute], 1_023));

        async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            yield return scene.Process(Block(0, 1_024, false));
            scene.RequestMode(true);
            await Task.Yield();
            yield return scene.Process(Block(1_024, 427, false));
            yield return scene.Process(Block(1_451, 613, false));
            yield return scene.Process(Block(2_064, 1_008, false));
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
