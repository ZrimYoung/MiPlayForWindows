using System.Diagnostics;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterDriftRecoveryTests
{
    [Theory]
    [InlineData(220, false)]
    [InlineData(220, true)]
    [InlineData(-90, false)]
    [InlineData(75, true)]
    public void PersistentErrorRecoversFromLostReferenceOrSlowRamp(int milliseconds, bool ramp)
    {
        var readings = Run(i => ramp ? Math.Sign(milliseconds) * Math.Min(Math.Abs(milliseconds), i / 25 * 7)
            : i == 0 ? null : milliseconds);
        var final = readings[^1];
        Assert.InRange(final.CoarseRealignments, 1, 4);
        Assert.InRange(Math.Abs(final.PhaseErrorMilliseconds!.Value), 0, 39.99);
        Assert.Equal(Math.Sign(milliseconds), Math.Sign(final.LastRealignmentFrames));
        Assert.InRange(Math.Abs(final.LastRealignmentFrames), 40 * 48, 100 * 48);
        Assert.False(final.LastRealignmentInQuietAudio);
        Assert.Equal(850, final.ConfiguredDelayMilliseconds);
        Assert.Equal(0, final.ConfiguredDelayRevision);
        Assert.Equal(0, final.Underflows);
        Assert.Equal(0, final.Reprimes);
        Assert.Equal(0, final.SafetyDiscardedFrames);
    }

    [Theory]
    [InlineData(0, true, true, false)]
    [InlineData(8, true, true, false)]
    [InlineData(25, false, true, false)]
    [InlineData(25, true, false, false)]
    [InlineData(25, true, true, true)]
    [InlineData(-25, true, true, true)]
    public void TrackChangeUsesOnlyARealQuietInterval(int phase, bool change, bool quiet, bool correct)
    {
        var readings = Run(_ => phase, change, quiet);
        var final = readings[^1];
        Assert.Equal(correct ? 1 : 0, final.CoarseRealignments);
        Assert.Equal(correct, final.LastRealignmentInQuietAudio);
        Assert.Equal(0, final.ConfiguredDelayRevision);
        if (correct) Assert.InRange(Math.Abs(final.PhaseErrorMilliseconds!.Value), 0, 5);
    }

    [Fact]
    public void StableMediumStepPrefersQuietAndCancelsOnReversalOrMissingReference()
    {
        var quiet = Run(_ => 60, quiet: true);
        var audible = Run(_ => 60);
        Assert.True(quiet[^1].LastRealignmentInQuietAudio);
        Assert.False(audible[^1].LastRealignmentInQuietAudio);
        Assert.True(quiet.FindIndex(x => x.CoarseRealignments == 1) < audible.FindIndex(x => x.CoarseRealignments == 1));
        Assert.Equal(0, Run(i => i < 100 ? 60 : i == 100 ? null : 0)[^1].CoarseRealignments);
        Assert.Equal(0, Run(i => i < 100 ? 60 : 0)[^1].CoarseRealignments);
    }

    [Fact]
    public void AManualChangeSupersedesAPendingCorrectionAndKeepsTheNewSetting()
    {
        var last = Run(_ => 65, manual: true)[^1];
        Assert.Equal(0, last.CoarseRealignments);
        Assert.Equal(785, last.ConfiguredDelayMilliseconds);
        Assert.Equal(1, last.ConfiguredDelayRevision);
        Assert.InRange(Math.Abs(last.PhaseErrorMilliseconds!.Value), 0, 2);
    }

    [Fact]
    public void AStaleOrIsolatedReferenceCannotTrimAnyOutput()
    {
        Assert.Equal(0, Run(i => i % 100 == 0 ? 220 : 0)[^1].CoarseRealignments);
        Assert.Equal(0, Run(_ => null)[^1].CoarseRealignments);
        Assert.Equal(0, Run(i => i < 125 ? null : 0)[^1].CoarseRealignments);
    }

    // Feed a memory-only delay line every 10 ms, then observe its output with
    // 50 ms device padding at the production 250 ms hardware polling interval.
    private static List<WindowsTheaterEndpointSyncDiagnostics> Run(Func<int, int?> phase,
        bool change = false, bool quiet = false, bool manual = false)
    {
        var delay = new TheaterStereoDelay(850, 100, trackHardwareClock: true);
        var source = new TheaterStereoFrame[480];
        if (!quiet) Array.Fill(source, new TheaterStereoFrame(.25f, -.25f));
        var output = new byte[480 * 8];
        var readings = new List<WindowsTheaterEndpointSyncDiagnostics>();
        for (var i = -400; i <= 1600; i++)
        {
            var frame = (i + 400L) * 480;
            if (manual && i == 100) delay.SetDelay(785);
            delay.Push(source, frame, false);
            delay.Read(output, 0, output.Length);
            if (i % 25 != 0) continue;
            var delta = i < 0 ? 0 : phase(i);
            var now = (i + 400L) * Stopwatch.Frequency / 100;
            WindowsTheaterSyncAnchor? anchor = delta is { } ms
                ? new WindowsTheaterSyncAnchor(frame + (ms - 500) * 48, now, 1, now)
                    { TrackGeneration = change && i >= 0 ? 2 : 1 } : null;
            var reading = delay.ObserveHardwarePosition(frame - 5 * 480, now, anchor);
            if (i >= 0) readings.Add(reading);
        }
        return readings;
    }
}
