using MiPlay.Platform.Windows;
using NAudio.CoreAudioApi;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterCaptureSchedulingTests
{
    [Fact]
    public void SharedLoopbackPollsEveryFiveMillisecondsWithOneHundredMillisecondsOfCapacity()
    {
        var plan = WindowsTheaterCapture.SharedPlan(DataFlow.Render);
        Assert.Equal(AudioClientStreamFlags.Loopback, plan.Flags);
        Assert.Equal(TimeSpan.FromMilliseconds(100).Ticks, plan.Duration100ns);
        Assert.Equal(5, plan.PollMs);
    }

    [Theory]
    [InlineData(DataFlow.Render, true)]
    [InlineData(DataFlow.Capture, false)]
    [InlineData(DataFlow.Capture, true)]
    public void RecordingAndFallbackKeepTheExistingSharedEventPlan(DataFlow flow, bool fallback)
    {
        var plan = WindowsTheaterCapture.SharedPlan(flow, fallback);
        Assert.Equal(WindowsTheaterCapture.GetStreamFlags(flow, false), plan.Flags);
        Assert.Equal(0L, plan.Duration100ns);
        Assert.Equal(0, plan.PollMs);
    }

    [Fact]
    public void AudioRegistrationIsReleasedExactlyOnce()
    {
        var releases = new List<nint>();
        var scope = TheaterCaptureScheduling.Enter((string task, ref uint index) =>
        {
            Assert.Equal("Audio", task);
            Assert.Equal(0u, index);
            return 42;
        }, handle => { releases.Add(handle); return true; });
        Assert.Empty(releases);
        scope.Dispose();
        scope.Dispose();
        Assert.Equal((nint)42, Assert.Single(releases));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrRefusedRegistrationFallsBackWithoutReverting(bool missing)
    {
        using var scope = TheaterCaptureScheduling.Enter(
            (string task, ref uint index) => missing ? throw new DllNotFoundException() : 0,
            _ => throw new InvalidOperationException("No task was registered."));
    }
}
