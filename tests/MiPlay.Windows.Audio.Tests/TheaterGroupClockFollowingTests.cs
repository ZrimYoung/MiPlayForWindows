using System.Diagnostics;
using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;
using Xunit;
using Xunit.Abstractions;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterGroupClockFollowingTests(ITestOutputHelper output)
{
    private const int SampleRate = TheaterAudioBlock.SampleRate;
    private const int FramesPerMillisecond = SampleRate / 1_000;

    [Theory]
    [InlineData(100, -200)]
    [InlineData(-200, 100)]
    public void LocalRenderRemainsNearItsCalibratedGroupPhaseDespiteIndependentClocks(int capturePpm, int renderPpm)
    {
        const int callbackFrames = 480;
        const int renderPaddingFrames = 960;
        const int elapsedSeconds = 20 * 60;
        const int captureRateInterval = 6_000;
        const double groupDelay = .750;
        var delay = new TheaterStereoDelay(750, 100, trackHardwareClock: true);
        var capture = Enumerable.Repeat(new TheaterStereoFrame(.5f, -.25f), callbackFrames).ToArray();
        var rendered = new byte[callbackFrames * 8];
        var nominalPeriod = callbackFrames / (double)SampleRate;
        var renderPeriod = callbackFrames / (SampleRate * (1 + renderPpm / 1_000_000d));
        var captureIndex = 0;
        var renderIndex = 0;
        var captureAt = 0d;
        var renderAt = 0d;
        var maximumPhaseMovement = 0d;
        var finalPhaseMovement = 0d;
        var lowestRenderedLevel = 1f;
        var activeReferenceCount = 0;
        double? calibratedOffset = null;
        WindowsTheaterEndpointSyncDiagnostics? lastObservation = null;

        while (Math.Min(captureAt, renderAt) < elapsedSeconds)
        {
            if (captureAt <= renderAt)
            {
                // An ordinary WASAPI discontinuity flag arrives with consecutive source samples.
                delay.Push(capture, (long)captureIndex * callbackFrames, discontinuity: captureIndex == 60_000);
                captureIndex++;
                // The source presents 48 kHz on the group timeline, but arrives on either
                // side of that rate in successive minutes, with independent callback jitter.
                var cycle = captureIndex % (2 * captureRateInterval);
                var clockOffset = Math.Min(cycle, 2 * captureRateInterval - cycle) * capturePpm / 1_000_000d;
                captureAt = (captureIndex - clockOffset) * nominalPeriod + ((captureIndex * 37 % 17) - 8) * .0002;
                continue;
            }

            delay.Read(rendered, 0, rendered.Length);
            if (renderAt >= 2)
                lowestRenderedLevel = Math.Min(lowestRenderedLevel,
                    MemoryMarshal.Cast<byte, TheaterStereoFrame>(rendered)[^1].Left);

            if (renderIndex % 5 == 0)
            {
                // A freshly sent packet schedules future presentation. The hardware cursor
                // points at previously submitted audio still passing through render padding.
                var sourceSample = (long)(renderAt * SampleRate / 1_024) * 1_024;
                var presentationAt = sourceSample / (double)SampleRate + groupDelay;
                var now = Ticks(renderAt);
                var anchor = new WindowsTheaterSyncAnchor(sourceSample, Ticks(presentationAt), 1, now);
                var heardFrame = Math.Max(0, (long)renderIndex * callbackFrames - renderPaddingFrames);
                lastObservation = delay.ObserveHardwarePosition(heardFrame, now, anchor);
                if (lastObservation.FollowingReference) activeReferenceCount++;

                if (renderAt >= 15 && lastObservation.PlayedSourceSample is { } played)
                {
                    var expected = (renderAt - groupDelay) * SampleRate;
                    var actualOffset = expected - played;
                    calibratedOffset ??= actualOffset;
                    finalPhaseMovement = (actualOffset - calibratedOffset.Value) / FramesPerMillisecond;
                    maximumPhaseMovement = Math.Max(maximumPhaseMovement, Math.Abs(finalPhaseMovement));
                }
            }

            renderIndex++;
            renderAt = renderIndex * renderPeriod;
        }

        var last = Assert.IsType<WindowsTheaterEndpointSyncDiagnostics>(lastObservation);
        var detail = $"Capture {capturePpm} ppm, renderer {renderPpm} ppm, " +
            $"phase movement {finalPhaseMovement:F3} ms at end (max {maximumPhaseMovement:F3} ms), " +
            $"trim {last.CorrectionPpm:F2} ppm, buffer {last.BufferedFrames} frames, " +
            $"underflows {last.Underflows}, reprimes {last.Reprimes}, discards {last.SafetyDiscardedFrames}";
        output.WriteLine(detail);
        Assert.NotNull(calibratedOffset);
        Assert.True(activeReferenceCount > 20_000 && last.FollowingReference, detail);
        Assert.True(maximumPhaseMovement <= 12, detail);
        Assert.True(Math.Abs(last.CorrectionPpm + renderPpm) <= 75, detail);
        Assert.True(last.Underflows == 0 && last.Reprimes == 0 && last.SafetyDiscardedFrames == 0, detail);
        Assert.InRange(lowestRenderedLevel, .4999f, .5001f);
    }

    [Fact]
    public void FollowerRequiresFreshReadingsAfterEpochChangeWhilePreservingTheCalibration()
    {
        var follower = new TheaterLocalSyncFollower();
        const int calibratedOffset = 3_600;
        var firstTime = Ticks(4);
        var start = new WindowsTheaterSyncAnchor(5 * SampleRate, Ticks(5), 1, firstTime);

        for (var i = 0; i < 4; i++)
        {
            var at = firstTime + i * Stopwatch.Frequency / 20;
            var heard = 4 * SampleRate + i * SampleRate / 20 - calibratedOffset;
            var phase = follower.Observe(heard, at, start);
            if (i < 3) Assert.Null(phase);
            else Assert.Equal(0, phase);
        }

        var slightLag = follower.Observe(4.2 * SampleRate - calibratedOffset - 48, Ticks(4.2), start);
        Assert.True(slightLag > 0);
        Assert.Null(follower.Observe(null, Ticks(4.25), start));
        Assert.Null(follower.Observe(5 * SampleRate, Ticks(5), start));

        const int alteredPhase = 9_600;
        var next = new WindowsTheaterSyncAnchor(6 * SampleRate, Ticks(6), 2, Ticks(5));
        for (var i = 0; i < 4; i++)
        {
            var at = Ticks(5) + i * Stopwatch.Frequency / 20;
            var heard = 5 * SampleRate + i * SampleRate / 20 - alteredPhase;
            var phase = follower.Observe(heard, at, next);
            if (i < 3) Assert.Null(phase);
            else Assert.Equal(alteredPhase - calibratedOffset, phase);
        }

        Assert.Equal(2, follower.ReferenceEpoch);
    }

    [Fact]
    public void ALocalUnderrunKeepsTheCalibratedPhaseButAManualDelayChangeRecalibrates()
    {
        const int callbackFrames = 480;
        var source = Enumerable.Repeat(new TheaterStereoFrame(.5f, -.25f), 11 * callbackFrames).ToArray();
        var destination = new byte[callbackFrames * 8];
        var delay = new TheaterStereoDelay(0, 100, trackHardwareClock: true);
        long outputFrame = 0;

        delay.Push(source, 0, false);
        for (var i = 0; i < 3; i++) Assert.Null(RenderAndReadPosition().PhaseErrorMilliseconds);
        Assert.Equal(0, RenderAndReadPosition().PhaseErrorMilliseconds);

        // Consume buffered audio then render another 90 ms without incoming source PCM.
        for (var i = 4; i < 19; i++) RenderAndReadPosition();
        var starved = RenderAndReadPosition();
        Assert.Null(starved.PlayedSourceSample);
        Assert.Equal(1, starved.Underflows);

        delay.Push(source, source.Length, false);
        for (var i = 0; i < 3; i++) Assert.Null(RenderAndReadPosition().PhaseErrorMilliseconds);
        var resumed = RenderAndReadPosition();
        Assert.Equal(90, resumed.PhaseErrorMilliseconds);
        Assert.Equal(1, resumed.Reprimes);
        Assert.Equal(0, resumed.SafetyDiscardedFrames);

        delay.SetDelay(20);
        Assert.Null(RenderAndReadPosition().PlayedSourceSample);
        Assert.Null(RenderAndReadPosition().PlayedSourceSample);
        for (var i = 0; i < 3; i++) Assert.Null(RenderAndReadPosition().PhaseErrorMilliseconds);
        Assert.Equal(0, RenderAndReadPosition().PhaseErrorMilliseconds);

        WindowsTheaterEndpointSyncDiagnostics RenderAndReadPosition()
        {
            delay.Read(destination, 0, destination.Length);
            var now = Ticks(10 + outputFrame / (double)SampleRate);
            var anchor = new WindowsTheaterSyncAnchor(outputFrame + 3_840, now, 1, now);
            var observation = delay.ObserveHardwarePosition(outputFrame, now, anchor);
            outputFrame += callbackFrames;
            return observation;
        }
    }

    [Theory]
    [InlineData(-350, 690, 500, true)]
    [InlineData(-350, 50, 0, false)]
    [InlineData(160, 320, 0, true)]
    public void LargeNetworkClockStepRealignsWithinQueueHeadroomAndRespectsRenderPadding(
        int stepMilliseconds, int initialDelayMilliseconds, int captureStallMilliseconds, bool fullyRecoverable)
    {
        const int callbackFrames = 480;
        const int callbackMilliseconds = callbackFrames / FramesPerMillisecond;
        const int renderPaddingCallbacks = 20;
        const int manualDelayChangeMilliseconds = 40;
        const int manualChangeAt = 225;
        const int clockChangeAt = 500;
        const int initialGroupDelayMilliseconds = 500;
        var captureStallStartsAt = clockChangeAt - captureStallMilliseconds / callbackMilliseconds;
        var delay = new TheaterStereoDelay(initialDelayMilliseconds, 100, trackHardwareClock: true);
        var source = Enumerable.Repeat(new TheaterStereoFrame(.5f, -.25f), callbackFrames).ToArray();
        var destination = new byte[callbackFrames * 8];
        long nextCaptureSample = 0;
        double? originalOffset = null;
        double? manuallyCalibratedOffset = null;
        double? finalOffset = null;
        var furthestOppositeMovement = 0d;
        var correctedBy = double.NaN;
        int? firstRealignmentSeenAt = null;
        var unsettledHardwareReadings = 0;
        WindowsTheaterEndpointSyncDiagnostics? lastObservation = null;

        for (var i = 0; i < 2_000; i++)
        {
            if (i == manualChangeAt)
                delay.SetDelay(initialDelayMilliseconds + manualDelayChangeMilliseconds);

            var firstSample = (long)i * callbackFrames;
            if (i < captureStallStartsAt || i >= clockChangeAt)
            {
                delay.Push(source, nextCaptureSample, discontinuity: captureStallMilliseconds != 0 && i == clockChangeAt);
                nextCaptureSample += callbackFrames;
            }
            delay.Read(destination, 0, destination.Length);
            if (i % 5 != 0) continue;

            // The driver is behind the frames that Read has already accepted. A correction
            // made to queued PCM cannot show up in the hardware phase for another 200 ms.
            var heardFrame = Math.Max(0, (long)(i - renderPaddingCallbacks) * callbackFrames);
            var time = (double)firstSample / SampleRate;
            var now = Ticks(time);
            var epoch = i < clockChangeAt ? 1 : 2;
            var expectedGroupSample = firstSample - initialGroupDelayMilliseconds * FramesPerMillisecond;
            if (epoch == 2) expectedGroupSample += stepMilliseconds * FramesPerMillisecond;
            var publishedAt = i < captureStallStartsAt || epoch == 2 ? now :
                Ticks(captureStallStartsAt * callbackMilliseconds / 1_000d);
            var anchor = new WindowsTheaterSyncAnchor(expectedGroupSample, now, epoch, publishedAt);
            lastObservation = delay.ObserveHardwarePosition(heardFrame, now, anchor);
            if (lastObservation.CoarseRealignments > 0) firstRealignmentSeenAt ??= i;
            if (firstRealignmentSeenAt is { } first && i - first < renderPaddingCallbacks - 5)
            {
                // A stale view of pre-splice audio is not evidence that it needs a second correction.
                Assert.Null(lastObservation.PhaseErrorMilliseconds);
                unsettledHardwareReadings++;
            }
            if (lastObservation.PlayedSourceSample is not { } played) continue;

            var rawOffset = (expectedGroupSample - played) / FramesPerMillisecond;
            if (i == manualChangeAt - 25) originalOffset = rawOffset;
            if (i == clockChangeAt - 25) manuallyCalibratedOffset = rawOffset;
            if (i < clockChangeAt || manuallyCalibratedOffset is not { } calibrated) continue;

            var residual = rawOffset - calibrated;
            if (Math.Abs(residual) <= 25 && double.IsNaN(correctedBy))
                correctedBy = time - clockChangeAt * callbackMilliseconds / 1_000d;
            furthestOppositeMovement = Math.Max(furthestOppositeMovement, -Math.Sign(stepMilliseconds) * residual);
            finalOffset = rawOffset;
        }

        var last = Assert.IsType<WindowsTheaterEndpointSyncDiagnostics>(lastObservation);
        var beforeManual = Assert.IsType<double>(originalOffset);
        var calibratedOffset = Assert.IsType<double>(manuallyCalibratedOffset);
        var settledOffset = Assert.IsType<double>(finalOffset);
        var detail = $"network step {stepMilliseconds} ms, manual delta {calibratedOffset - beforeManual:F3} ms, " +
            $"settled residual {settledOffset - calibratedOffset:F3} ms after {correctedBy:F3} s, " +
            $"opposite overshoot {furthestOppositeMovement:F3} ms, adjustments {last.CoarseRealignments}, " +
            $"last adjustment {last.LastRealignmentFrames / (double)FramesPerMillisecond:F3} ms, " +
            $"buffer {last.BufferedFrames} frames, " +
            $"underflows {last.Underflows}, reprimes {last.Reprimes}, discards {last.SafetyDiscardedFrames}";
        output.WriteLine(detail);
        Assert.InRange(calibratedOffset - beforeManual, manualDelayChangeMilliseconds - 1,
            manualDelayChangeMilliseconds + 1);
        Assert.True(last.CoarseRealignments == 1 && unsettledHardwareReadings >= 2, detail);
        Assert.Equal(Math.Sign(stepMilliseconds), Math.Sign(last.LastRealignmentFrames));
        if (fullyRecoverable)
        {
            Assert.True(Math.Abs(settledOffset - calibratedOffset) <= 25, detail);
            Assert.True(correctedBy <= 12, detail);
        }
        else
        {
            // Limited headroom allows partial recovery while keeping the hardware stream running.
            Assert.InRange(settledOffset - calibratedOffset, -275, -25);
        }
        Assert.True(furthestOppositeMovement <= 30, detail);
        Assert.True(last.Underflows == 0 && last.Reprimes == 0 && last.SafetyDiscardedFrames == 0, detail);
    }

    [Theory]
    [InlineData(200, 40, -50, true, -1)]
    [InlineData(200, 40, 50, false, -1)]
    [InlineData(200, 320, -50, false, 1)]
    [InlineData(200, 320, 50, true, 1)]
    [InlineData(780, 730, 160, true, 1)]
    public void QueueGuardLetsGroupCorrectionsMoveTheBufferInTheSafeDirection(
        int targetMilliseconds, int bufferedMilliseconds, int referencePhaseMilliseconds,
        bool shouldFollow, int correctionDirection)
    {
        var clock = new TheaterLocalClockRecovery();
        clock.Observe(targetMilliseconds * FramesPerMillisecond, SampleRate);

        clock.Observe(bufferedMilliseconds * FramesPerMillisecond, SampleRate,
            referencePhaseMilliseconds * FramesPerMillisecond);

        Assert.Equal(shouldFollow, clock.FollowingReference);
        Assert.Equal(correctionDirection, Math.Sign(clock.CorrectionPpm));
        Assert.InRange(Math.Abs(clock.CorrectionPpm), 0, 5);
    }

    [Fact]
    public void RenderPositionMapLeavesHardwareSilenceUnattributedAndPreservesFractionalPositions()
    {
        var positions = new TheaterLocalRenderPositions();
        positions.Append(480, 480, 0, 0, 1);
        positions.Append(480, 120, 360, 8_000, 1.0002);
        positions.Append(480, 0, 200, 8_360.072, 1.0002);

        Assert.Null(positions.SourceSampleAt(479));
        Assert.Null(positions.SourceSampleAt(599.9));
        Assert.Equal(8_000, positions.SourceSampleAt(600));
        Assert.Equal(8_000 + 12.5 * 1.0002, positions.SourceSampleAt(612.5));
        Assert.Equal(8_360.072, positions.SourceSampleAt(960));
        Assert.Null(positions.SourceSampleAt(1_160));

        positions.Invalidate();
        Assert.Null(positions.SourceSampleAt(960));
        positions.Append(480, 0, 480, 99_999, 1);
        Assert.Equal(99_999, positions.SourceSampleAt(1_440));
    }

    private static long Ticks(double seconds) => (long)Math.Round(seconds * Stopwatch.Frequency);
}
