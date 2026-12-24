using DLNACast.Core.MiPlay;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class TheaterStreamingPeakTests
{
    [Fact]
    public void SlowWriteStaysWithTheAffectedRouteAndDoesNotLeakIntoTheNextWindow()
    {
        var slow = new TheaterStreamingDiagnosticThrottle();
        var other = new TheaterStreamingDiagnosticThrottle();
        Assert.True(slow.TrySample(Reading(25, 90, 1), 0, 1000, out _));
        var blocked = Reading(50, 220, 1);
        blocked = blocked with { Diagnostics = blocked.Diagnostics! with { MaximumMediaWriteMilliseconds = 183 } };
        Assert.False(slow.TrySample(blocked, 533, 1000, out _));
        var current = Reading(75, 220, 1);
        Assert.True(other.TrySample(current, 1066, 1000, out _, out var independent));
        Assert.Equal(0, independent.Diagnostics!.MaximumMediaWriteMilliseconds);
        Assert.True(slow.TrySample(current, 1066, 1000, out _, out var logged));
        Assert.Equal(183, logged.Diagnostics!.MaximumMediaWriteMilliseconds);
        Assert.True(slow.TrySample(Reading(125, 90, 1), 2132, 1000, out _, out var next));
        Assert.Equal(0, next.Diagnostics!.MaximumMediaWriteMilliseconds);
    }

    [Fact]
    public void KeepsSkippedPeaksIndependentlyAndUsesLatestCounters()
    {
        var sampler = new TheaterStreamingDiagnosticThrottle();
        var other = new TheaterStreamingDiagnosticThrottle();
        Assert.True(sampler.TrySample(Reading(25, 90, 1), 0, 1000, out _));
        Assert.False(sampler.TrySample(Reading(50, 191, 2), 533, 1000, out _, out _));
        var latest = Reading(75, 89, 7);
        Assert.True(other.TrySample(latest, 1066, 1000, out _, out var independent));
        Assert.Same(latest, independent);
        Assert.True(sampler.TrySample(latest, 1066, 1000, out _, out var sample));
        Assert.Equal(Reading(75, 191, 7), sample);
        Assert.Equal(89, latest.Diagnostics!.MaximumMediaSendGapMilliseconds);

        Assert.False(sampler.TrySample(latest with { Message = "volume" }, 1100, 1000, out _));
        Assert.False(sampler.TrySample(Reading(100, 88, 3), 1599, 1000, out _));
        Assert.True(sampler.TrySample(Reading(125, 91, 1), 2132, 1000, out _, out var next));
        Assert.Equal(Reading(125, 91, 3), next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconnectOrCounterRestartDropsUnpublishedPeaks(bool reconnect)
    {
        var sampler = new TheaterStreamingDiagnosticThrottle();
        Assert.True(sampler.TrySample(Reading(100, 90, 1), 0, 1000, out _));
        Assert.False(sampler.TrySample(Reading(125, 191, 19), 533, 1000, out _));
        if (reconnect)
            Assert.False(sampler.TrySample(new(DesktopCastState.Reconnecting, "retry"), 600, 1000, out _));
        var first = reconnect ? 150 : 0;
        Assert.False(sampler.TrySample(Reading(first, 105, 3), 700, 1000, out _));
        Assert.True(sampler.TrySample(Reading(first + 25, 88, 1), 1233, 1000, out var epoch, out var sample));
        Assert.Equal(2, epoch);
        Assert.Equal(Reading(first + 25, 105, 3), sample);
    }

    private static CastStatus Reading(long units, double gap, double skew) =>
        new(DesktopCastState.Casting, "playing", Diagnostics: new(MiPlayCastState.Streaming, "playing",
            AccessUnits: units, MaximumMediaSendGapMilliseconds: gap, MaximumInterReceiverSendSkewMilliseconds: skew));
}
