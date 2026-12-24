using MiPlay.Core.Audio;

namespace MiPlay.Tests;

public sealed class TheaterAudioMixTests
{
    private static readonly TheaterChannel[] Stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];

    [Theory]
    [InlineData(TheaterSurroundMode.Automatic, true, true, false)]
    [InlineData(TheaterSurroundMode.Original, false, false, false)]
    [InlineData(TheaterSurroundMode.StereoOnly, true, false, false)]
    [InlineData(TheaterSurroundMode.All, true, true, true)]
    public void SurroundModeUsesTheOriginalChannelLayout(TheaterSurroundMode mode, bool addsToStereo,
        bool addsTo51, bool addsTo71)
    {
        var surround = new TheaterSurroundProcessor(1, mode);
        // The reversed stereo order still represents an exact front-left and front-right source.
        var stereo = surround.Process(new(0, [TheaterChannel.FrontRight, TheaterChannel.FrontLeft], [-.5f, .5f]));
        Assert.Equal<float>([.5f, -.5f, 0f, 0f], stereo.InterleavedSamples[..4]);
        Assert.Equal(addsToStereo, stereo.InterleavedSamples[4] > 0f);
        Assert.Equal(addsToStereo, stereo.InterleavedSamples[5] > 0f);

        TheaterChannel[] side51 = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
            TheaterChannel.LowFrequency, TheaterChannel.SideLeft, TheaterChannel.SideRight];
        var surround51 = surround.Process(new(1, side51, [.5f, -.5f, .125f, -.125f, .25f, -.25f]));
        Assert.Equal<float>([.5f, -.5f, .125f, -.125f], surround51.InterleavedSamples[..4]);
        Assert.Equal(addsTo51, surround51.InterleavedSamples[4] > 0f);
        Assert.Equal(addsTo51, surround51.InterleavedSamples[5] > 0f);
        Assert.Equal<float>([.25f, -.25f], surround51.InterleavedSamples[6..]);

        // An eight-channel stream must remain untouched until there is sustained evidence of padding.
        var padded71 = new TheaterAudioBlock(2, TheaterAudioBlock.Surround71Layout, [.5f, -.5f, 0f, 0f, 0f, 0f, 0f, 0f]);
        var surround71 = surround.Process(padded71);
        Assert.Equal(addsTo71, surround71.InterleavedSamples[4] > 0f);
        Assert.Equal(addsTo71, surround71.InterleavedSamples[5] > 0f);
        if (!addsTo71) Assert.Same(padded71, surround71);
    }

    [Fact]
    public void AutomaticKeepsComplete71InAnyOrder()
    {
        var order = TheaterAudioBlock.Surround71Layout.Reverse().ToArray();
        float[] canonical = [.5f, -.5f, .125f, -.125f, .25f, -.25f, .375f, -.375f];
        var surround = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);

        var block = surround.Process(new(0, order, canonical.Reverse().ToArray()));

        Assert.Same(TheaterAudioBlock.Surround71Layout, block.Channels);
        Assert.Equal(canonical, block.InterleavedSamples);
    }

    [Fact]
    public void AutomaticTreatsEightLanesWithoutTheComplete71LayoutAsEligible()
    {
        var layout = TheaterAudioBlock.Surround71Layout.ToArray();
        layout[6] = TheaterChannel.BackCenter;
        var surround = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);

        var block = surround.Process(new(0, layout, [.5f, -.5f, 0f, 0f, 0f, 0f, 0f, 0f]));

        Assert.True(block.InterleavedSamples[4] > 0f);
        Assert.True(block.InterleavedSamples[5] > 0f);
    }

    [Theory]
    [InlineData(TheaterSurroundMode.Automatic)]
    [InlineData(TheaterSurroundMode.Original)]
    [InlineData(TheaterSurroundMode.StereoOnly)]
    [InlineData(TheaterSurroundMode.All)]
    public void TwoChannelsWithoutBothStereoFrontsDoNotAddAmbience(TheaterSurroundMode mode)
    {
        var surround = new TheaterSurroundProcessor(1, mode);

        var block = surround.Process(new(0, [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter], [.5f, -.5f]));

        Assert.Equal<float>([.5f, 0f, -.5f, 0f, 0f, 0f, 0f, 0f], block.InterleavedSamples);
    }

    [Theory]
    [InlineData(TheaterChannel.BackLeft, TheaterChannel.BackRight, 0f)]
    [InlineData(TheaterChannel.SideLeft, TheaterChannel.SideRight, 0f)]
    [InlineData(TheaterChannel.BackLeft, TheaterChannel.BackRight, 1f)]
    [InlineData(TheaterChannel.SideLeft, TheaterChannel.SideRight, 1f)]
    public void MapsBothNative51LayoutsToCanonical71(TheaterChannel surroundLeft, TheaterChannel surroundRight, float strength)
    {
        TheaterChannel[] sourceLayout = [surroundRight, TheaterChannel.LowFrequency, TheaterChannel.FrontLeft,
            TheaterChannel.FrontRight, surroundLeft, TheaterChannel.FrontCenter];
        TheaterChannel[] targetLayout = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
            TheaterChannel.LowFrequency, TheaterChannel.BackLeft, TheaterChannel.BackRight, TheaterChannel.SideLeft,
            TheaterChannel.SideRight];
        var block = new TheaterAudioBlock(75, sourceLayout, [.75f, .125f, .25f, .25f, .625f, .5f], true);

        var result = new TheaterSurroundProcessor(strength).Process(block);

        Assert.Equal(targetLayout, result.Channels);
        Assert.Equal(75, result.FirstSample);
        Assert.True(result.Discontinuity);
        var expected = surroundLeft == TheaterChannel.BackLeft
            ? new[] { .25f, .25f, .5f, .125f, .625f, .75f, 0f, 0f }
            : new[] { .25f, .25f, .5f, .125f, 0f, 0f, .625f, .75f };
        Assert.Equal(expected, result.InterleavedSamples);
    }

    [Fact]
    public void NativeAndPadded71RearsGetOnlyAGentleAddition()
    {
        var stereo = new TheaterAudioBlock(0, Stereo, [1f, -1f]);
        var native = new TheaterAudioBlock(0, TheaterAudioBlock.Surround71Layout, [1f, -1f, .3f, .4f, .5f, -.6f, .7f, -.8f]);
        var padded = native with { InterleavedSamples = [1f, -1f, 0f, 0f, 0f, 0f, 0f, 0f] };
        Assert.Same(native, new TheaterSurroundProcessor(0).Process(native));

        var stereoUpmix = new TheaterSurroundProcessor(1).Process(stereo).InterleavedSamples;
        var nativeUpmix = new TheaterSurroundProcessor(1).Process(native).InterleavedSamples;
        var paddedUpmix = new TheaterSurroundProcessor(1).Process(padded).InterleavedSamples;

        Assert.NotEqual(stereoUpmix[4], stereoUpmix[5]);
        Assert.Equal(native.InterleavedSamples[..4], nativeUpmix[..4]);
        Assert.Equal(native.InterleavedSamples[6..], nativeUpmix[6..]);
        foreach (var rear in new[] { 4, 5 })
        {
            Assert.True(Math.Abs(paddedUpmix[rear]) > 0);
            Assert.True(Math.Abs(paddedUpmix[rear]) < Math.Abs(stereoUpmix[rear]));
            Assert.Equal(paddedUpmix[rear], nativeUpmix[rear] - native.InterleavedSamples[rear], 6);
        }
    }

    [Fact]
    public void RearMixUsesOnlyAvailableHeadroom()
    {
        var block = new TheaterAudioBlock(0, TheaterAudioBlock.Surround71Layout, [1f, -1f, .2f, .1f, .99f, .99f, 0, 0]);

        var result = new TheaterSurroundProcessor(1).Process(block).InterleavedSamples;

        Assert.Equal<float>([1, 1], result[4..6]);
    }

    [Fact]
    public void RearAmbienceCanFoldToOneSpeakerWithoutCanceling()
    {
        const int frames = 4_800;
        var source = new float[frames * 2];
        for (var frame = 0; frame < frames; frame++)
        {
            var sample = .75f * MathF.Sin(frame * (100 * MathF.Tau / TheaterAudioBlock.SampleRate));
            source[frame * 2] = sample;
            source[frame * 2 + 1] = -sample;
        }

        var result = new TheaterSurroundProcessor(1).Process(new(0, Stereo, source));
        var mixer = new TheaterStereoMixer(new([TheaterChannel.BackLeft, TheaterChannel.BackRight], []), result.Channels);
        var maximum = 0f;
        for (var frame = frames / 2; frame < frames; frame++)
        {
            mixer.Mix(result.InterleavedSamples.AsSpan(frame * result.Channels.Count, result.Channels.Count), out var mono, out _);
            maximum = Math.Max(maximum, Math.Abs(mono));
        }

        Assert.InRange(maximum, .28f, .57f);
    }

    [Fact]
    public void BackCenterFoldsIntoTheRearPairInCutMode()
    {
        TheaterChannel[] layout = [TheaterChannel.FrontCenter, TheaterChannel.BackCenter];

        var result = new TheaterSurroundProcessor(0).Process(new(0, layout, [.5f, .5f]));

        Assert.Equal(.5f, result.InterleavedSamples[2]);
        Assert.Equal(.353553f, result.InterleavedSamples[4], 6);
        Assert.Equal(result.InterleavedSamples[4], result.InterleavedSamples[5]);
    }

    [Fact]
    public void RearFiltersContinueAcrossBlocksAndResetOnDiscontinuity()
    {
        var first = Enumerable.Range(0, 300).SelectMany(_ => new[] { .4f, -.4f }).ToArray();
        var centered = new[] { .6f, .6f };
        var continuous = new TheaterSurroundProcessor(1);
        var uninterrupted = new TheaterSurroundProcessor(1).Process(new(0, Stereo, [..first, ..centered]));

        continuous.Process(new(0, Stereo, first));
        var tail = continuous.Process(new(300, Stereo, centered));
        var reset = continuous.Process(new(301, Stereo, centered, true));

        Assert.Equal(uninterrupted.InterleavedSamples[^8..], tail.InterleavedSamples);
        Assert.Equal<float>([.6f, .6f, 0, 0, 0, 0, 0, 0], reset.InterleavedSamples);
    }

    [Fact]
    public void StereoMixerUsesIndependentSidesAndOnlyPresentUniqueChannels()
    {
        TheaterChannel[] layout = [TheaterChannel.SideRight, TheaterChannel.FrontLeft, TheaterChannel.FrontCenter];
        var mix = new TheaterStereoMix(
            [TheaterChannel.FrontCenter, TheaterChannel.BackLeft, TheaterChannel.FrontLeft, TheaterChannel.FrontLeft],
            [TheaterChannel.SideRight]);
        var mixer = new TheaterStereoMixer(mix, layout);

        mixer.Mix([-.5f, .75f, .25f], out var left, out var right);

        Assert.Equal(.75f + .25f * .70710678f, left, 6);
        Assert.Equal(-.5f, right);
    }

    [Fact]
    public void StereoMixerSupportsMuteAndBoundsCoherentOrInvalidSamples()
    {
        var mixer = new TheaterStereoMixer(new(Stereo, []), Stereo);

        mixer.Mix([2, 1], out var left, out var right);
        Assert.Equal(1, left);
        Assert.Equal(0, right);

        mixer.Mix([float.NaN, -1], out left, out right);
        Assert.Equal(-1f, left);
        Assert.Equal(0, right);
        Assert.Throws<ArgumentException>(() => mixer.Mix([1], out _, out _));
    }

    [Fact]
    public void ACompositeMonitorKeepsFrontsAtUnityAndDoesNotDiluteCenterOrBassWithSilentChannels()
    {
        var custom = TheaterStereoMix.DefaultStereo with { IsDownmix = false };
        var mixer = new TheaterStereoMixer(custom, TheaterAudioBlock.Surround71Layout);

        mixer.Mix([.5f, -.25f, 0, 0, 0, 0, 0, 0], out var left, out var right);
        Assert.Equal(.5f, left);
        Assert.Equal(-.25f, right);

        mixer.Mix([0, 0, .5f, 0, 0, 0, 0, 0], out left, out right);
        Assert.Equal(.5f * .70710678f, left, 6);
        Assert.Equal(left, right);

        mixer.Mix([0, 0, 0, .5f, 0, 0, 0, 0], out left, out right);
        Assert.Equal(.25f, left);
        Assert.Equal(left, right);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    public void OverloadedCustomMixAppliesLinkedPeakReductionBeforeSelectingAStereoPairSide(int downmixSide)
    {
        var mixer = new TheaterStereoMixer(new(
                [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter],
                [TheaterChannel.FrontRight, TheaterChannel.FrontCenter], DownmixSide: downmixSide),
            [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter]);

        mixer.Mix([1f, -.25f, .75f], out var left, out var right);

        var sharedCenter = .75f * .70710678f;
        var limitedRight = (-.25f + sharedCenter) / (1f + sharedCenter);
        Assert.Equal(downmixSide > 0 ? limitedRight : 1f, left, 6);
        Assert.Equal(downmixSide < 0 ? 1f : limitedRight, right, 6);
    }
}
