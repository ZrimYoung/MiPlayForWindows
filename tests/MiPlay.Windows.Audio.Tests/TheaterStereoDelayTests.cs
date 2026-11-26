using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;
using Xunit;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterStereoDelayTests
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

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void SourceDiscontinuityPurgesStaleQueuedFrames(bool explicitDiscontinuity, int frameGap)
    {
        var delay = new TheaterStereoDelay(0, 100);
        delay.Push(Constant(60, .7f, .7f), 0, false);
        Assert.Equal(.7f, Read(delay, 10)[^1].Left);

        delay.Push(Constant(20, -.3f, .2f), Frames(60) + frameGap, explicitDiscontinuity);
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
