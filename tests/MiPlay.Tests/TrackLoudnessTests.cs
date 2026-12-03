using System.Text.Json;
using MiPlay.Core.Audio;

namespace MiPlay.Tests;

public sealed class TrackLoudnessTests
{
    private static readonly TheaterChannel[] Stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];
    private static readonly TrackLoudnessOptions Enabled = new(Enabled: true);

    [Fact]
    public void Reference997HzFullScaleMonoIsMinusThreeLufs()
    {
        var meter = new TrackLoudnessMeter([TheaterChannel.FrontLeft]);
        meter.Add(Tone(0, 2, 1, [TheaterChannel.FrontLeft]));
        Assert.InRange(meter.IntegratedLufs!.Value, -3.04, -2.98);
        Assert.InRange(meter.SamplePeak, .999, 1);
    }

    [Fact]
    public void LfeDoesNotContributeAndSurroundWeightIsOnePointFourOne()
    {
        var front = new TrackLoudnessMeter([TheaterChannel.FrontLeft]);
        var rear = new TrackLoudnessMeter([TheaterChannel.BackLeft]);
        var lfe = new TrackLoudnessMeter([TheaterChannel.LowFrequency]);
        front.Add(Tone(0, 1, .1f, [TheaterChannel.FrontLeft]));
        rear.Add(Tone(0, 1, .1f, [TheaterChannel.BackLeft]));
        lfe.Add(Tone(0, 1, .9f, [TheaterChannel.LowFrequency]));
        Assert.Equal(10 * Math.Log10(1.41), rear.IntegratedLufs!.Value - front.IntegratedLufs!.Value, 8);
        Assert.Null(lfe.IntegratedLufs);
        Assert.True(lfe.SamplePeak > .89);
    }

    [Fact]
    public void AbsoluteAndRelativeGatesExcludeSilenceAndVeryQuietTail()
    {
        var reference = new TrackLoudnessMeter(Stereo);
        reference.Add(Tone(0, 4, .1f, Stereo));
        var withTail = new TrackLoudnessMeter(Stereo);
        withTail.Add(Tone(0, 4, .1f, Stereo));
        withTail.Add(Tone(4 * 48000, 8, .00001f, Stereo));
        Assert.InRange(withTail.IntegratedLufs!.Value - reference.IntegratedLufs!.Value, -.25, 0);
        var silent = new TrackLoudnessMeter(Stereo);
        silent.Add(Tone(0, 1, 0, Stereo));
        Assert.Null(silent.IntegratedLufs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstPlayUsesOnePresetThenReplayUsesCompleteLearnedLoudness(bool paddedStereo)
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled with { StereoPresetDb = 3 });
        processor.UpdateTrack(Track("quiet", 0));
        for (var second = 0; second < 30; second++)
        {
            processor.UpdateTrack(Track("quiet", second));
            processor.Process(Input(second * 48000, second < 15 ? .02f : .04f));
            Assert.Equal(3, processor.Current.GainDb);
            Assert.False(processor.Current.HasLearned);
        }
        processor.UpdateTrack(Track("quiet", 30));
        processor.EndSession();
        Assert.Single(processor.ExportState().Measurements);
        processor.UpdateTrack(Track("quiet", 0));
        processor.Process(Input(0, .02f));
        var fixedGain = processor.Current.GainDb;
        Assert.InRange(fixedGain, 7, 18);
        Assert.True(processor.Current.HasLearned);
        Assert.Equal("learned", processor.Current.GainSource);
        processor.UpdateTrack(Track("quiet", 1));
        processor.Process(Input(48000, .4f));
        Assert.Equal(fixedGain, processor.Current.GainDb);

        TheaterAudioBlock Input(long firstSample, float amplitude) => paddedStereo
            ? Tone(firstSample, 1, amplitude, TheaterAudioBlock.Surround71Layout, frontOnly: true)
            : Tone(firstSample, 1, amplitude, Stereo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnmeasuredAutomaticTrackNeverInfersTheBoostPresetFromAnEightChannelEndpoint(bool activeSurround)
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled with { MultichannelPresetDb = 9 });
        processor.UpdateTrack(Track("mix", 0));
        var input = Tone(0, 1, .1f, TheaterAudioBlock.Surround71Layout, frontOnly: !activeSurround);
        Assert.Same(input, processor.Process(input));
        Assert.Equal(8, processor.Current.RawChannelCount);
        Assert.Equal(0, processor.Current.GainDb);
        Assert.Equal("preset", processor.Current.GainSource);
    }

    [Fact]
    public void MultichannelPresetIsSixDbWithLinkedChannelsAndUnchangedTimeline()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("multi", 0));
        processor.SetTrackKind(TrackLoudnessKind.Multichannel);
        var input = new TheaterAudioBlock(4321, TheaterAudioBlock.Surround71Layout,
            [.01f, -.02f, .03f, -.04f, .05f, -.06f, .07f, -.08f]);
        var output = processor.Process(input);
        Assert.Equal(6, processor.Current.GainDb);
        Assert.Equal(input.FirstSample, output.FirstSample);
        Assert.Same(input.Channels, output.Channels);
        Assert.Equal(input.Discontinuity, output.Discontinuity);
        for (var index = 0; index < input.InterleavedSamples.Length; index++)
            Assert.Equal(input.InterleavedSamples[index] * Math.Pow(10, .3), output.InterleavedSamples[index], 7);
        Assert.Equal(.01f, input.InterleavedSamples[0]);
        processor.Process(input with { FirstSample = 4322, InterleavedSamples = [.05f, -.05f, 0, 0, 0, 0, 0, 0] });
        Assert.Equal(6, processor.Current.GainDb);
    }

    [Fact]
    public void PresetPreferenceWaitsForNextPlayButManualAndEnabledAreExplicitImmediateActions()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        processor.SetOptions(Enabled with { StereoPresetDb = 9 });
        Assert.Equal(0, processor.Current.GainDb);
        processor.SetManualGain(4.5);
        Assert.Equal(4.5, processor.Current.GainDb);
        Assert.Equal("manual", processor.Current.GainSource);
        processor.SetOptions(Enabled with { Enabled = false, StereoPresetDb = 9 });
        Assert.Equal(0, processor.Current.GainDb);
        processor.SetOptions(Enabled with { StereoPresetDb = 9 });
        Assert.Equal(4.5, processor.Current.GainDb);
        processor.SetManualGain(null);
        Assert.Equal(0, processor.Current.GainDb);
        processor.EndSession();
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        Assert.Equal(9, processor.Current.GainDb);
    }

    [Fact]
    public void ExplicitTrackKindHandlesStereoDolbyAndPaddedStereoWithoutPretendingToDetectCodec()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        processor.SetTrackKind(TrackLoudnessKind.Multichannel);
        Assert.Equal(6, processor.Current.GainDb);
        processor.SetTrackKind(TrackLoudnessKind.Stereo);
        Assert.Equal(0, processor.Current.GainDb);
        processor.SetTrackKind(TrackLoudnessKind.Automatic);
        Assert.Equal(TrackLoudnessKind.Automatic, processor.Current.Kind);
        Assert.Equal(0, processor.Current.GainDb);
    }

    [Theory]
    [InlineData("midpoint")]
    [InlineData("skip")]
    [InlineData("backward")]
    [InlineData("discontinuity")]
    [InlineData("partial")]
    [InlineData("silent")]
    public void IncompleteOrUntrustworthyCaptureNeverBecomesLearned(string problem)
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        var start = problem == "midpoint" ? 10 : 0;
        processor.UpdateTrack(Track("song", start));
        for (var second = start; second < (problem == "partial" ? 5 : 30); second++)
        {
            var position = second;
            if (problem == "skip" && second >= 10) position += 6;
            if (problem == "backward" && second >= 20) position -= 6;
            processor.UpdateTrack(Track("song", position));
            var block = Tone((second - start) * 48000, 1, problem == "silent" ? 0 : .1f, Stereo);
            processor.Process(block with { Discontinuity = problem == "discontinuity" && second == 15 });
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Empty(processor.ExportState().Measurements);
    }

    [Fact]
    public void PauseSamplesAreExcludedAndDoNotSpoilAContinuousFullPlay()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        long firstSample = 0;
        for (var second = 0; second < 30; second++)
        {
            if (second == 15)
            {
                processor.UpdateTrack(Track("song", second) with { Playing = false });
                processor.Process(Tone(firstSample, 2, 0, Stereo));
                firstSample += 2 * 48000;
            }
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(firstSample, 1, .1f, Stereo));
            firstSample += 48000;
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Equal(30, Assert.Single(processor.ExportState().Measurements).CapturedSeconds);
    }

    [Fact]
    public void CacheSeparatesRawLayoutAndCaptureIdentity()
    {
        var learned = Measurement("source-A", Stereo, -30, .05);
        var processor = new TrackLoudnessProcessor();
        processor.RestoreState(new(Enabled, [], [learned]));
        processor.UpdateTrack(Track("source-A", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        Assert.True(processor.Current.HasLearned);
        Assert.Equal(12, processor.Current.GainDb);
        processor.EndSession();
        processor.UpdateTrack(Track("source-A", 0));
        processor.Process(Tone(0, 1, .1f, TheaterAudioBlock.Surround71Layout));
        Assert.False(processor.Current.HasLearned);
        Assert.Equal(0, processor.Current.GainDb);
        processor.EndSession();
        processor.UpdateTrack(Track("source-B", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        Assert.False(processor.Current.HasLearned);
        Assert.Equal(0, processor.Current.GainDb);
    }

    [Fact]
    public void LearnedPeakCeilingIsFixedAndExplicitFallbackClippingIsCounted()
    {
        var processor = new TrackLoudnessProcessor();
        processor.RestoreState(new(Enabled, [], [Measurement("song", Stereo, -40, .8)]));
        processor.UpdateTrack(Track("song", 0));
        processor.Process(new(0, Stereo, [.001f, -.001f]));
        var gain = processor.Current.GainDb;
        Assert.Equal(-1 - 20 * Math.Log10(.8), gain, 9);
        var clip = processor.Process(new(1, Stereo, [2f, -2f, float.NaN, float.PositiveInfinity]));
        Assert.Equal<float>([1, -1, 0, 0], clip.InterleavedSamples);
        Assert.Equal(4, processor.Current.ClippedSamples);
        Assert.Equal(gain, processor.Current.GainDb);
    }

    [Fact]
    public void PersistenceIsBoundedValidatedAndForgettingDoesNotMoveCurrentGain()
    {
        var processor = new TrackLoudnessProcessor();
        var entries = Enumerable.Range(0, 300).Select(index => Measurement(index.ToString(), Stereo, -30, .1)).ToArray();
        processor.RestoreState(new(Enabled, [new("299", TrackLoudnessKind.Stereo, 4)], entries));
        Assert.Equal(256, processor.ExportState().Measurements.Length);
        var json = JsonSerializer.Serialize(processor.ExportState());
        var restored = new TrackLoudnessProcessor();
        restored.RestoreState(JsonSerializer.Deserialize<TrackLoudnessState>(json)!);
        restored.UpdateTrack(Track("299", 0));
        restored.Process(Tone(0, 1, .1f, Stereo));
        Assert.Equal(4, restored.Current.GainDb);
        var revision = restored.Revision;
        restored.ForgetTrackLearning();
        Assert.False(restored.Current.HasLearned);
        Assert.Null(restored.Current.LearnedLufs);
        Assert.Equal(4, restored.Current.GainDb);
        Assert.True(restored.Revision > revision);
        Assert.Equal(4, Assert.Single(restored.ExportState().Overrides).ManualGainDb);
    }

    [Fact]
    public void ZeroGainBypassesAllocationAndStreamingMetersDoNotDirtyPersistentState()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        var revision = processor.Revision;
        var block = Tone(0, 1, .1f, Stereo);
        Assert.Same(block, processor.Process(block));
        Assert.Equal(revision, processor.Revision);
        Assert.NotNull(processor.Current.MeasuredLufs);
    }

    [Fact]
    public void InitialWasapiDiscontinuityIsAllowedButSmallSkippedSectionIsNotLearned()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        for (var second = 0; second < 30; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo) with { Discontinuity = second == 0 });
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Single(processor.ExportState().Measurements);

        // A one-second skip can fit a loose timeline jitter threshold. The actual coverage check must still reject it.
        processor.UpdateTrack(Track("skip", 0));
        for (var second = 0; second < 29; second++)
        {
            processor.UpdateTrack(Track("skip", second < 10 ? second : second + 1));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo));
        }
        processor.UpdateTrack(Track("skip", 30));
        processor.EndSession();
        Assert.Single(processor.ExportState().Measurements);
    }

    [Fact]
    public void RawLayoutChangeDoesNotChangeTheGainOrCreateAWholeTrackMeasurement()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        for (var second = 0; second < 30; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(second * 48000, 1, .1f, second < 15 ? Stereo : TheaterAudioBlock.Surround71Layout));
            Assert.Equal(0, processor.Current.GainDb);
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Empty(processor.ExportState().Measurements);
    }

    [Fact]
    public void SameSongRestartBeginsANewOccurrenceAndCanLearnTheCompleteRetry()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(Track("song", 0));
        for (var second = 0; second < 10; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo));
        }
        processor.SetOptions(Enabled with { StereoPresetDb = 3 });
        processor.UpdateTrack(Track("song", 0));
        Assert.Empty(processor.ExportState().Measurements);
        for (var second = 0; second < 30; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone((second + 10) * 48000, 1, .1f, Stereo));
            Assert.Equal(3, processor.Current.GainDb);
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Single(processor.ExportState().Measurements);
    }

    [Fact]
    public void MissingMetadataUsesBaseGainWithoutLearningOrRememberingSong()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled with { StereoPresetDb = 2, MultichannelPresetDb = 9 });
        processor.Process(Tone(0, 1, .01f, TheaterAudioBlock.Surround71Layout));
        Assert.Equal(2, processor.Current.GainDb);
        Assert.Equal("preset", processor.Current.GainSource);
        Assert.False(processor.Current.CanLearn);
        processor.SetManualGain(3);
        Assert.Equal(2, processor.Current.GainDb);
        processor.EndSession();
        Assert.Empty(processor.ExportState().Measurements);
        Assert.Empty(processor.ExportState().Overrides);
    }

    [Fact]
    public void DisabledIsAStrictBypassIncludingHotAndNonFinitePcm()
    {
        var processor = new TrackLoudnessProcessor();
        processor.UpdateTrack(Track("song", 0));
        var input = new TheaterAudioBlock(0, Stereo, [2, -2, float.NaN, float.PositiveInfinity]);
        Assert.Same(input, processor.Process(input));
        Assert.Equal(0, processor.Current.ClippedSamples);
        Assert.Equal("disabled", processor.Current.GainSource);
    }

    [Fact]
    public void ForcedFormatPartitionsMeasurementsAndChangingKindInvalidatesTheMixedPass()
    {
        var processor = new TrackLoudnessProcessor();
        processor.RestoreState(new(Enabled, [], [Measurement("song", Stereo, -30, .05)]));
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        Assert.Equal(12, processor.Current.GainDb);
        processor.SetTrackKind(TrackLoudnessKind.Multichannel);
        Assert.False(processor.Current.HasLearned);
        Assert.Equal(6, processor.Current.GainDb);
        Assert.False(processor.Current.CanLearn);
        for (var second = 1; second < 30; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo));
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Single(processor.ExportState().Measurements);
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        Assert.Equal(6, processor.Current.GainDb);
        Assert.True(processor.Current.CanLearn);
    }

    [Fact]
    public void TemporaryMetadataOutageRetainsGainWhenSameTrackResumesAndCannotPoisonLearning()
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled with { StereoPresetDb = 3 });
        processor.UpdateTrack(Track("song", 0));
        processor.Process(Tone(0, 1, .1f, Stereo));
        processor.UpdateTrack(Track("song", 1));
        processor.SetOptions(Enabled with { StereoPresetDb = 9 });
        processor.SuspendTrack();
        processor.Process(Tone(48000, 1, .1f, Stereo));
        Assert.Equal(3, processor.Current.GainDb);
        Assert.Equal("song", processor.Current.TrackKey);
        Assert.False(processor.Current.CanLearn);
        Assert.Equal(1, processor.Current.LearningSeconds);
        for (var second = 2; second < 30; second++)
        {
            processor.UpdateTrack(Track("song", second));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo));
            Assert.Equal(3, processor.Current.GainDb);
            Assert.False(processor.Current.CanLearn);
        }
        processor.UpdateTrack(Track("song", 30));
        processor.EndSession();
        Assert.Empty(processor.ExportState().Measurements);
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(19, false)]
    public void CoarseFirstMetadataTimestampStillRequiresTheEntireAudioDuration(int capturedSeconds, bool learns)
    {
        var processor = new TrackLoudnessProcessor();
        processor.SetOptions(Enabled);
        processor.UpdateTrack(new("poll-jitter", "poll-jitter", 1, 20, true));
        for (var second = 0; second < capturedSeconds; second++)
        {
            processor.UpdateTrack(new("poll-jitter", "poll-jitter", Math.Min(20, second + 1), 20, true));
            processor.Process(Tone(second * 48000, 1, .1f, Stereo));
        }
        processor.UpdateTrack(new("poll-jitter", "poll-jitter", 20, 20, true));
        processor.EndSession();
        Assert.Equal(learns ? 1 : 0, processor.ExportState().Measurements.Length);
    }

    private static TrackLoudnessTrack Track(string key, double position) => new(key, key, position, 30, true);
    private static TrackLoudnessMeasurement Measurement(string key, IReadOnlyList<TheaterChannel> channels, double lufs, double peak) =>
        new(key, string.Join(",", channels.Select(channel => (int)channel)) + ":0", lufs, peak, 30, 30);

    private static TheaterAudioBlock Tone(long first, int seconds, float amplitude, IReadOnlyList<TheaterChannel> channels, bool frontOnly = false)
    {
        var samples = new float[seconds * 48000 * channels.Count];
        for (var frame = 0; frame < seconds * 48000; frame++)
        {
            var value = amplitude * (float)Math.Sin(2 * Math.PI * 997 * (first + frame) / 48000);
            for (var channel = 0; channel < channels.Count; channel++)
                if (!frontOnly || channels[channel] is TheaterChannel.FrontLeft or TheaterChannel.FrontRight)
                    samples[frame * channels.Count + channel] = value;
        }
        return new(first, channels, samples);
    }
}
