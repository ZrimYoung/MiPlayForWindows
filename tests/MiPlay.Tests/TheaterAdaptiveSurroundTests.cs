using MiPlay.Core.Audio;
using static MiPlay.Core.Audio.TheaterChannel;

namespace MiPlay.Tests;

public sealed class TheaterAdaptiveSurroundTests
{
    private static readonly IReadOnlyList<TheaterChannel> Bus = TheaterAudioBlock.Surround71Layout;
    private static readonly TheaterChannel[] Stereo = [FrontLeft, FrontRight];
    private const int Second = TheaterAudioBlock.SampleRate;
    private const int Warm = Second * 3 / 2;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PaddedStereoFadesInWithinOneSecondAndReachesFullStereoStrength(bool reverse)
    {
        var layout = reverse ? Bus.Reverse().ToArray() : Bus;
        var adaptive = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Automatic);
        var reference = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Automatic);
        int[] sizes = [257, 611, 1024, 379];
        int first = 0, partialFrames = 0;
        for (var packet = 0; first < Warm; packet++)
        {
            var count = Math.Min(sizes[packet % sizes.Length], Warm - first);
            var actual = adaptive.Process(Input(first, count, layout, Stereo));
            var expected = reference.Process(Input(first, count, Stereo, Stereo));
            for (var frame = 0; frame < count && first + frame < Second; frame++)
            {
                var rear = frame * 8 + 4;
                var full = Math.Abs(expected.InterleavedSamples[rear]);
                var level = Math.Abs(actual.InterleavedSamples[rear]);
                if (first + frame < Second / 10) Assert.Equal(0f, level);
                if (full > .001f && level > full * .05f && level < full * .95f) partialFrames++;
            }
            first += count;
        }
        Assert.True(partialFrames > 100, "Expected a gradual fade before the one-second mark.");
        var capture = Input(Warm, 480, layout, Stereo);
        var untouched = capture.InterleavedSamples.ToArray();
        var steady = adaptive.Process(capture);
        Assert.Equal(untouched, capture.InterleavedSamples);
        var stereo = reference.Process(Input(Warm, 480, Stereo, Stereo));
        Assert.Equal(TheaterAmbienceTarget.Rear, steady.AmbienceTarget);
        foreach (var lane in new[] { BackLeft, BackRight })
        {
            Assert.True(Peak(stereo, lane) > .001f);
            Assert.InRange(Peak(steady, lane) / Peak(stereo, lane), .99f, 1.01f);
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(.0000001f)]
    public void SilenceAndNoiseFloorCannotPrimeTheDetector(float level)
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        var quiet = Input(0, Warm, Bus, Stereo, level);
        AssertDry(processor, quiet);
        AssertDry(processor, Input(Warm, 480, Bus, Stereo));
    }

    [Theory]
    [InlineData(FrontCenter)]
    [InlineData(LowFrequency)]
    public void CenterOrLfeActivityDistinguishesMultichannelFromStereo(TheaterChannel native)
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        AssertDry(processor, Input(0, Warm, Bus, [FrontLeft, FrontRight, native]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeSurroundReclaimsItsLanesWithinThirtyMillisecondsForTheRestOfTheStream(bool lostPacket)
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        var padded = processor.Process(Input(0, Warm, Bus, Stereo));
        Assert.True(Peak(padded, BackLeft) > .001f);
        const int fade = Second * 30 / 1000;
        processor.Process(Input(Warm, 257, Bus, Bus));
        processor.Process(Input(Warm + 257, fade - 257, Bus, Bus));
        AssertDry(processor, Input(Warm + fade, Second, Bus, Bus));
        for (var i = 1; i <= 9; i++)
        {
            var quiet = Input(Warm + fade + i * Second, Second, Bus, Stereo);
            AssertDry(processor, quiet with { Discontinuity = lostPacket && i == 2 });
        }
    }

    [Fact]
    public void CaptureGapCannotEraseANativeBurstShorterThanOneObservationWindow()
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        Assert.Equal(TheaterAmbienceTarget.Rear, processor.Process(Input(0, Warm, Bus, Stereo)).AmbienceTarget);
        processor.Process(Input(Warm, 257, Bus, Bus));
        processor.Process(Input(Warm + 257, 1440, Bus, Stereo) with { Discontinuity = true });
        AssertDry(processor, Input(Warm + 257 + 1440, Warm, Bus, Stereo));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FivePointOneFillsOnlyTheMissingPair(bool nativeSides, bool padded)
    {
        TheaterChannel[] active = [FrontLeft, FrontRight, FrontCenter, LowFrequency,
            nativeSides ? SideLeft : BackLeft, nativeSides ? SideRight : BackRight];
        var layout = padded ? Bus : active;
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        processor.Process(Input(0, Warm, layout, active));
        var result = processor.Process(Input(Warm, 480, layout, active));
        var original = Input(Warm, 480, Bus, active);
        Assert.Equal(nativeSides ? TheaterAmbienceTarget.Rear : TheaterAmbienceTarget.Side, result.AmbienceTarget);
        foreach (var lane in Bus.Except(active)) Assert.True(Peak(result, lane) > .001f);
        foreach (var lane in active)
            for (var i = (int)lane; i < result.InterleavedSamples.Length; i += 8)
                Assert.Equal(original.InterleavedSamples[i], result.InterleavedSamples[i]);
    }

    [Theory]
    [InlineData(false, TheaterSurroundMode.Automatic)]
    [InlineData(true, TheaterSurroundMode.Original)]
    [InlineData(true, TheaterSurroundMode.StereoOnly)]
    public void StandardAndManualBypassModesKeepPaddedStereoDry(bool cinema, TheaterSurroundMode mode)
    {
        var scene = new TheaterPlaybackScene(cinema, 1, mode);
        var input = Input(0, Warm, Bus, Stereo);
        var expected = input.InterleavedSamples.ToArray();
        Assert.Equal(expected, scene.Process(input).InterleavedSamples);
    }

    [Fact]
    public void SwitchingModesKeepsTheDetectorWarmWithoutAddingAmbienceToTheStandardBus()
    {
        var scene = new TheaterPlaybackScene(false, .5f, TheaterSurroundMode.Automatic, -4);
        var warm = scene.Process(Input(0, Warm, Bus, Stereo));
        Assert.Equal(0f, Peak(warm, BackLeft));
        scene.RequestMode(true);
        var frames = TheaterAudioModeBlend.TransitionFrames + 1;
        var intoCinema = scene.Process(Input(Warm, frames, Bus, Stereo));
        Assert.Equal(0f, Peak(intoCinema, BackLeft));
        Assert.NotNull(intoCinema.ModeBlend!.CinemaSamples);
        Assert.True(Peak(intoCinema with { InterleavedSamples = intoCinema.ModeBlend.CinemaSamples! }, BackLeft) > .001f);
        var steady = scene.Process(Input(Warm + frames, 480, Bus, Stereo));
        Assert.Equal(TheaterAmbienceTarget.Rear, steady.AmbienceTarget);
        scene.RequestMode(false);
        var back = scene.Process(Input(Warm + frames + 480, frames, Bus, Stereo));
        Assert.Equal(0f, Peak(back, BackLeft));
        Assert.Equal(0f, Peak(scene.Process(Input(Warm + 2 * frames + 480, 480, Bus, Stereo)), BackLeft));
    }

    [Theory]
    [InlineData(TheaterDetectionMode.TrackStart)]
    [InlineData(TheaterDetectionMode.Locked)]
    [InlineData(TheaterDetectionMode.Continuous)]
    public void ANewTrackClearsNativeProtectionAndConfirmsStereoWithinEightHundredMilliseconds(
        TheaterDetectionMode detection)
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Automatic, detection: detection);
        for (var i = 0; i < 9; i++)
            Assert.Equal(TheaterAmbienceTarget.None, scene.Process(Input(i * Second, Second, Bus, Bus)).AmbienceTarget);

        scene.BeginTrack();
        const int start = 9 * Second;
        const int confirm = Second * 4 / 5;
        var early = scene.Process(Input(start, confirm - 960, Bus, Stereo));
        Assert.Equal(0f, Peak(early, BackLeft));
        var onset = scene.Process(Input(start + early.FrameCount, 960 + 48, Bus, Stereo));
        Assert.Equal(TheaterAmbienceTarget.Rear, onset.AmbienceTarget);
        Assert.True(Peak(onset, BackLeft) > .0001f);
    }

    [Theory]
    [InlineData(TheaterDetectionMode.TrackStart)]
    [InlineData(TheaterDetectionMode.Locked)]
    public void OpeningWindowDoesNotAddANewTargetAfterEightActiveSeconds(TheaterDetectionMode detection)
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic, detection);
        TheaterChannel[] dialogue = [FrontLeft, FrontRight, FrontCenter];
        for (var i = 0; i < 8; i++)
            processor.Process(Input(i * Second, Second, Bus, dialogue));
        AssertDry(processor, Input(8 * Second, Warm, Bus, [.. dialogue, SideLeft, SideRight]));
    }

    [Fact]
    public void LeadingSilenceDoesNotUseUpTheOpeningWindow()
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic);
        for (var i = 0; i < 9; i++)
            processor.Process(Input(i * Second, Second, Bus, []));
        var start = processor.Process(Input(9 * Second, Warm, Bus, Stereo));
        Assert.Equal(TheaterAmbienceTarget.Rear, start.AmbienceTarget);
        Assert.True(Peak(start, BackLeft) > .001f);
    }

    [Theory]
    [InlineData(TheaterDetectionMode.TrackStart, false)]
    [InlineData(TheaterDetectionMode.Locked, true)]
    [InlineData(TheaterDetectionMode.Continuous, false)]
    public void OnlyLockedKeepsAddingAmbienceWhenNativeRearsArriveAfterTheOpeningWindow(
        TheaterDetectionMode detection, bool staysWet)
    {
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Automatic, detection: detection);
        for (var i = 0; i < 8; i++)
            scene.Process(Input(i * Second, Second, Bus, Stereo));
        var padded = scene.Process(Input(8 * Second, Second, Bus, Stereo));
        Assert.True(Peak(padded, BackRight) > .001f);
        scene.Process(Input(9 * Second, 1440, Bus, Bus));
        var native = Input(9 * Second + 1440, 960, Bus, Bus);
        var expected = native.InterleavedSamples.ToArray();
        var result = scene.Process(native);
        Assert.Equal(staysWet ? TheaterAmbienceTarget.Rear : TheaterAmbienceTarget.None, result.AmbienceTarget);
        if (staysWet) Assert.True(Peak(result, BackLeft) > Peak(native, BackLeft) + .001f);
        else Assert.Equal(expected, result.InterleavedSamples);
    }

    [Fact]
    public void ContinuousRechecksAfterFiveSecondsOfQuietSurroundWithoutATrackChange()
    {
        var processor = new TheaterSurroundProcessor(1, TheaterSurroundMode.Automatic, TheaterDetectionMode.Continuous);
        AssertDry(processor, Input(0, Second, Bus, Bus));
        for (var i = 1; i <= 5; i++)
            AssertDry(processor, Input(i * Second, Second, Bus, Stereo));
        var resumed = processor.Process(Input(6 * Second, Second, Bus, Stereo));
        Assert.Equal(TheaterAmbienceTarget.Rear, resumed.AmbienceTarget);
        Assert.True(Peak(resumed, BackRight) > .001f);
    }

    [Fact]
    public void ManualAllRetainsItsGentleAdditionOnEightChannels()
    {
        var padded = new TheaterSurroundProcessor(1, TheaterSurroundMode.All);
        var stereo = new TheaterSurroundProcessor(1, TheaterSurroundMode.All);
        padded.Process(Input(0, Warm, Bus, Stereo));
        stereo.Process(Input(0, Warm, Stereo, Stereo));
        var actual = padded.Process(Input(Warm, 480, Bus, Stereo));
        var full = stereo.Process(Input(Warm, 480, Stereo, Stereo));
        Assert.Equal(.2f, Peak(actual, BackLeft) / Peak(full, BackLeft), 5);
    }

    private static void AssertDry(TheaterSurroundProcessor processor, TheaterAudioBlock raw)
    {
        var expected = raw.InterleavedSamples.ToArray();
        var result = processor.Process(raw);
        Assert.Equal(TheaterAmbienceTarget.None, result.AmbienceTarget);
        Assert.Equal(expected, result.InterleavedSamples);
    }

    private static float Peak(TheaterAudioBlock block, TheaterChannel lane) =>
        Enumerable.Range(0, block.FrameCount).Max(frame => Math.Abs(block.InterleavedSamples[frame * 8 + (int)lane]));

    private static TheaterAudioBlock Input(int first, int count, IReadOnlyList<TheaterChannel> layout,
        IReadOnlyList<TheaterChannel> active, float level = .3f)
    {
        var samples = new float[count * layout.Count];
        for (var index = 0; index < layout.Count; index++)
        {
            var lane = layout[index];
            if (!active.Contains(lane)) continue;
            for (var frame = 0; frame < count; frame++)
            {
                var probe = level * ((first + frame) * 37 % 101 - 50) / 50f;
                samples[frame * layout.Count + index] = lane switch
                {
                    FrontLeft => probe,
                    FrontRight => -.5f * probe,
                    _ => .01f * ((int)lane + 1),
                };
            }
        }
        return new(first, layout, samples);
    }
}
