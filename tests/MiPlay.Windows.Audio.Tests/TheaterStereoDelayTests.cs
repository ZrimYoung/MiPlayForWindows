using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;
using Xunit;
using Xunit.Abstractions;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterStereoDelayTests(ITestOutputHelper output)
{
    [Fact]
    public void WaitsForConfiguredDelayAndAppliesOwnVolume()
    {
        var delay = new TheaterStereoDelay(120, 50);
        delay.Push(Constant(120, .6f, -.2f), 0, false);
        Assert.All(Read(delay, 40), frame => Assert.Equal(default, frame));

        delay.Push(Constant(35, .6f, -.2f), Frames(120), false);
        var output = Read(delay, 10);
        Assert.Equal(new TheaterStereoFrame(.3f, -.1f), output[^1]);

        delay.SetVolume(0);
        Assert.All(Read(delay, 10), frame => Assert.Equal(default, frame));
    }

    [Fact]
    public void IncreasingDelayTemporarilyPausesWithoutDiscardingQueuedAudio()
    {
        var delay = new TheaterStereoDelay(20, 100);
        delay.Push(Ramp(100), 0, false);
        Assert.Equal(.1f, Read(delay, 10)[^1].Left, 5);

        delay.SetDelay(40);
        Assert.Equal(0, Read(delay, 16)[^1].Left);
        var resumed = Read(delay, 14);
        Assert.Equal(0, resumed[0].Left);
        Assert.Equal(.2f, resumed[^1].Left, 5);
    }

    [Fact]
    public void DecreasingDelaySkipsOnlyTheRequestedFrames()
    {
        var delay = new TheaterStereoDelay(30, 100);
        delay.Push(Ramp(100), 0, false);
        Assert.Equal(.1f, Read(delay, 10)[^1].Left, 5);

        delay.SetDelay(20);
        Assert.Equal(.3f, Read(delay, 10)[^1].Left, 5);
    }

    [Fact]
    public void OverflowKeepsTheNewestFramesWithinThePlaybackBudget()
    {
        var delay = new TheaterStereoDelay(0, 100);
        delay.Push(Ramp(500), 0, false);
        Assert.Equal(.52f, Read(delay, 10)[^1].Left, 5);
    }

    [Fact]
    public void ContiguousCaptureFlagDoesNotForceAnother750MillisecondsOfBuffering()
    {
        var delay = new TheaterStereoDelay(750, 100);
        delay.Push(Constant(800, .6f, -.3f), 0, false);
        Assert.Equal(new TheaterStereoFrame(.6f, -.3f), Read(delay, 20)[^1]);

        // WASAPI and process capture number the next block consecutively even
        // when they report an interruption. Old PCM must still reach the sink.
        delay.Push(Constant(20, .3f, -.15f), Frames(800), true);
        Assert.Equal(Frames(800), delay.BufferedFrames);
        Assert.All(Read(delay, 780), frame => Assert.Equal(new TheaterStereoFrame(.6f, -.3f), frame));

        var splice = Read(delay, 20);
        Assert.InRange(splice[0].Left, .59f, .6f);
        Assert.Equal(new TheaterStereoFrame(.3f, -.15f), splice[^1]);
        Assert.Equal(0, delay.Underflows);
        Assert.Equal(0, delay.SafetyDiscardedFrames);
    }

    [Fact]
    public void ShortTimestampGapInsertsOnlyItsOwnDurationAtThePlaybackBoundary()
    {
        var delay = new TheaterStereoDelay(600, 100);
        delay.Push(Constant(650, .6f, -.3f), 0, false);
        Assert.Equal(new TheaterStereoFrame(.6f, -.3f), Read(delay, 50)[^1]);

        delay.Push(Constant(20, .3f, -.15f), Frames(662), false);
        Assert.Equal(Frames(632), delay.BufferedFrames);
        Assert.All(Read(delay, 600), frame => Assert.Equal(new TheaterStereoFrame(.6f, -.3f), frame));
        var gap = Read(delay, 12);
        Assert.InRange(gap[0].Left, .59f, .6f);
        Assert.Equal(default, gap[^1]);

        var resumed = Read(delay, 20);
        Assert.InRange(resumed[0].Left, 0, .01f);
        Assert.Equal(new TheaterStereoFrame(.3f, -.15f), resumed[^1]);
        Assert.Equal(0, delay.Underflows);
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 4801)]
    [InlineData(true, 0)]
    public void TimelineResetPurgesStaleQueuedFrames(bool resetTimeline, int frameGap)
    {
        var delay = new TheaterStereoDelay(0, 100);
        delay.Push(Constant(60, .7f, .7f), 0, false);
        Assert.Equal(.7f, Read(delay, 10)[^1].Left);

        delay.Push(Constant(20, -.3f, .2f), Frames(60) + frameGap, false, resetTimeline);
        Assert.Equal(0, Read(delay, 8)[^1].Left);

        delay.Push(Constant(15, -.3f, .2f), Frames(80) + frameGap, false);
        Assert.Equal(new TheaterStereoFrame(-.3f, .2f), Read(delay, 10)[^1]);
    }

    [Fact]
    public void RejectsReusingAnIdenticalCaptureEndpointBeforeOpeningAnyDevice()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new WindowsTheaterLocalOutput("same-id", new TheaterStereoMix([], []), 0, 100, "SAME-ID"));
        Assert.Contains("端点", error.Message);
    }

    [Theory]
    [InlineData(-200)]
    [InlineData(-100)]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(0)]
    [InlineData(-200, 0, 1440)]
    [InlineData(200, 0, 1440)]
    public void TwentyMinutesOfIndependentRenderClockAndCaptureJitterRemainBounded(int renderPpm, int manualDelay = 100, int renderFrames = 480)
    {
        var delay = new TheaterStereoDelay(manualDelay, 100);
        var input = Enumerable.Repeat(new TheaterStereoFrame(.6f, -.3f), 480).ToArray();
        var destination = new byte[renderFrames * 8];
        var captureAt = 0d; var renderAt = 0d;
        var captureIndex = 0;
        var minimum = int.MaxValue; var maximum = 0;
        var maximumCorrection = 0d;
        while (Math.Min(captureAt, renderAt) < 20 * 60)
        {
            if (captureAt <= renderAt)
            {
                delay.Push(input, (long)captureIndex * input.Length, false);
                captureIndex++;
                // Bounded +/-1.6ms arrival jitter, independent of the render clock.
                captureAt = captureIndex * .01 + ((captureIndex * 37 % 17) - 8) * .0002;
            }
            else
            {
                delay.Read(destination, 0, destination.Length);
                if (renderAt > 5)
                {
                    var frames = MemoryMarshal.Cast<byte, TheaterStereoFrame>(destination);
                    foreach (var frame in frames)
                    {
                        Assert.InRange(frame.Left, .59999f, .60001f);
                        Assert.InRange(frame.Right, -.30001f, -.29999f);
                    }
                    minimum = Math.Min(minimum, delay.BufferedFrames);
                    maximum = Math.Max(maximum, delay.BufferedFrames);
                    maximumCorrection = Math.Max(maximumCorrection, Math.Abs(delay.ClockCorrectionPpm));
                }
                renderAt += renderFrames / 48_000d / (1 + renderPpm / 1_000_000d);
            }
        }
        var detail = $"render={renderPpm}ppm manual={manualDelay}ms read={renderFrames}frames queue=[{minimum},{maximum}] correction={delay.ClockCorrectionPpm:F2}ppm max={maximumCorrection:F2}ppm";
        output.WriteLine(detail);
        Assert.True(delay.SafetyDiscardedFrames == 0 && delay.Underflows == 0, detail);
        Assert.True(maximum - minimum <= Frames(40), detail);
        Assert.True(minimum >= Frames(Math.Max(0, manualDelay - 25)) && maximum <= Frames(manualDelay + 70), detail);
        Assert.True(maximumCorrection <= 1_000, detail);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(20_000)]
    public void FractionalClockCorrectionPreservesStereoContinuityAndHighFrequencyLevel(int frequency)
    {
        var delay = new TheaterStereoDelay(40, 100);
        var input = new TheaterStereoFrame[480];
        var destination = new byte[480 * 8];
        var wave = Enumerable.Range(0, 4800).Select(i => (float)(.6 * Math.Sin(i * Math.Tau * frequency / 48_000))).ToArray();
        long sourceFrame = 0;
        var captureAt = 0d; var renderAt = 0d;
        var blocks = 0; var last = 0f; var maximumStep = 0f;
        var squares = 0d;
        while (Math.Min(captureAt, renderAt) < 180)
        {
            if (captureAt <= renderAt)
            {
                for (var i = 0; i < input.Length; i++)
                {
                    var sample = wave[(int)((sourceFrame + i) % wave.Length)];
                    input[i] = new(sample, -sample);
                }
                delay.Push(input, sourceFrame, false);
                sourceFrame += input.Length;
                captureAt += .01;
            }
            else
            {
                delay.Read(destination, 0, destination.Length);
                if (renderAt > 5)
                {
                    foreach (var frame in MemoryMarshal.Cast<byte, TheaterStereoFrame>(destination))
                    {
                        Assert.Equal(-frame.Left, frame.Right);
                        if (blocks > 0) maximumStep = Math.Max(maximumStep, Math.Abs(frame.Left - last));
                        last = frame.Left; blocks++;
                        squares += frame.Left * frame.Left;
                    }
                }
                renderAt += .01 / 1.0002;
            }
        }
        Assert.Equal(0, delay.SafetyDiscardedFrames);
        Assert.Equal(0, delay.Underflows);
        if (frequency == 400) Assert.InRange(maximumStep, .01f, .04f);
        var gain = Math.Sqrt(squares / blocks) / (.6 / Math.Sqrt(2));
        output.WriteLine($"{frequency}Hz gain={gain:F5}, maximum adjacent step={maximumStep:F5}");
        Assert.InRange(gain, .98, 1.03);
    }

    [Fact]
    public void DelayChangesAndSourceRecoveryKeepTheirManualMeaningWhileClocksDrift()
    {
        var delay = new TheaterStereoDelay(100, 100);
        var input = Enumerable.Repeat(new TheaterStereoFrame(.6f, -.3f), 480).ToArray();
        var destination = new byte[480 * 8];
        var captureAt = 0d; var renderAt = 0d; var captureIndex = 0;
        var setting = 100; var nextChange = 0;
        int[] settings = [350, 50, 0, 2_000, 100];
        var offsetMinimum = int.MaxValue; var offsetMaximum = int.MinValue;
        var lastChange = 0d;
        while (Math.Min(captureAt, renderAt) < 20 * 60)
        {
            if (captureAt <= renderAt)
            {
                delay.Push(input, (long)captureIndex * input.Length, false);
                captureIndex++;
                captureAt = captureIndex * .01;
            }
            else
            {
                if (nextChange < settings.Length && renderAt >= (nextChange + 1) * 180)
                {
                    setting = settings[nextChange++]; delay.SetDelay(setting); lastChange = renderAt;
                }
                delay.Read(destination, 0, destination.Length);
                if (renderAt > lastChange + 5)
                {
                    var relative = delay.BufferedFrames - Frames(setting);
                    offsetMinimum = Math.Min(offsetMinimum, relative); offsetMaximum = Math.Max(offsetMaximum, relative);
                    foreach (var frame in MemoryMarshal.Cast<byte, TheaterStereoFrame>(destination))
                        Assert.InRange(frame.Left, .59999f, .60001f);
                }
                renderAt += .01 / 1.0002;
            }
        }
        output.WriteLine($"hot delays 100/350/50/0/2000/100ms, queue offsets=[{offsetMinimum},{offsetMaximum}], correction={delay.ClockCorrectionPpm:F2}ppm");
        Assert.Equal(0, delay.SafetyDiscardedFrames);
        Assert.Equal(0, delay.Underflows);
        Assert.InRange(offsetMaximum - offsetMinimum, 0, Frames(40));
        var beforeReset = delay.ClockCorrectionPpm;
        Assert.NotEqual(0, beforeReset);
        var buffered = delay.BufferedFrames;
        delay.Push(input, (long)captureIndex++ * input.Length, true);
        Assert.Equal(beforeReset, delay.ClockCorrectionPpm);
        Assert.Equal(buffered + input.Length, delay.BufferedFrames);
        delay.Push(input, (long)captureIndex * input.Length, false, resetTimeline: true);
        Assert.Equal(0, delay.ClockCorrectionPpm);
        Assert.Equal(input.Length, delay.BufferedFrames);
    }

    [Fact]
    public void FractionalReadPreservesProviderByteAlignmentAndCallersOtherBytes()
    {
        var delay = new TheaterStereoDelay(0, 100);
        delay.Push(Constant(50, .6f, -.3f), 0, false);
        var destination = Enumerable.Repeat((byte)0xcc, 91).ToArray();
        Assert.Equal(83, delay.Read(destination, 4, 83));
        Assert.All(destination[..4], value => Assert.Equal(0xcc, value));
        Assert.All(destination[84..87], value => Assert.Equal(0, value));
        Assert.All(destination[87..], value => Assert.Equal(0xcc, value));
    }

    private static TheaterStereoFrame[] Read(TheaterStereoDelay delay, int milliseconds)
    {
        var bytes = new byte[Frames(milliseconds) * delay.WaveFormat.BlockAlign];
        Assert.Equal(bytes.Length, delay.Read(bytes, 0, bytes.Length));
        return MemoryMarshal.Cast<byte, TheaterStereoFrame>(bytes).ToArray();
    }

    private static TheaterStereoFrame[] Constant(int milliseconds, float left, float right) =>
        Enumerable.Repeat(new TheaterStereoFrame(left, right), Frames(milliseconds)).ToArray();

    private static TheaterStereoFrame[] Ramp(int milliseconds)
    {
        var frames = Frames(milliseconds);
        return Enumerable.Range(1, frames).Select(i => new TheaterStereoFrame(i / (float)frames, 0)).ToArray();
    }

    private static int Frames(int milliseconds) => milliseconds * (TheaterAudioBlock.SampleRate / 1000);
}
