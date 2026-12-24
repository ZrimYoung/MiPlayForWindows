using DLNACast.Core.MiPlay;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class ReceiverLatencyMonitorTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void RequiresPersistentChangeInOneDirectionAndClearsWithHysteresis(int sign)
    {
        var monitor = new ReceiverLatencyMonitor();
        var baseline = Warm(monitor);
        Assert.Equal(300, baseline.BaselineMs);
        Assert.Equal(1, baseline.BaselineId);
        Assert.Equal(ReceiverLatencyTrend.Tracking, Observe(monitor, 8, 300 - sign * 200).Trend);
        for (var i = 9; i < 12; i++)
            Assert.Equal(ReceiverLatencyTrend.Tracking, Observe(monitor, i, 300 + sign * 120).Trend);
        var result = Observe(monitor, 12, 300 + sign * 110);
        Assert.Equal(sign > 0 ? ReceiverLatencyTrend.High : ReceiverLatencyTrend.Low, result.Trend);
        Assert.Equal(sign * 110, result.DeltaMs);
        Assert.Equal(result.Trend, Observe(monitor, 13, 300 + sign * 75).Trend);
        Assert.Equal(ReceiverLatencyTrend.Tracking, Observe(monitor, 14, 300 + sign * 50).Trend);
        Assert.Equal(ReceiverLatencyTrend.Tracking, Observe(monitor, 15, 300 + sign * 150).Trend);
        Assert.Equal(ReceiverLatencyTrend.Tracking, Observe(monitor, 16, 300).Trend);
    }

    [Fact]
    public void UnstableOrStaleReportsCannotEstablishOrRetainABaseline()
    {
        var monitor = new ReceiverLatencyMonitor();
        for (var i = 1; i <= 12; i++)
            Assert.Equal(ReceiverLatencyTrend.Warming, Observe(monitor, i, i % 2 == 0 ? 200 : 500).Trend);
        for (var i = 13; i <= 19; i++) Observe(monitor, i, 300);
        Assert.Equal(1, Observe(monitor, 20, 300).BaselineId);
        foreach (var age in new double?[] { null, -1, double.NaN, 1001 })
            Assert.Equal(ReceiverLatencyTrend.Unavailable, Observe(monitor, 21, 500, age).Trend);
        for (var i = 22; i < 28; i++)
            Assert.Equal(ReceiverLatencyTrend.Warming, Observe(monitor, i, 500).Trend);
        Assert.Equal(new ReceiverLatencyObservation(ReceiverLatencyTrend.Tracking, 2, 500, 0),
            Observe(monitor, 28, 500));
    }

    [Fact]
    public void RestartsOnMissingReportsRepeatedPacketsOrLongSilence()
    {
        var missing = new ReceiverLatencyMonitor();
        Warm(missing);
        Assert.Equal(ReceiverLatencyTrend.Unavailable, Observe(missing, 8, null).Trend);
        Assert.Null(Observe(missing, 9, 400).DeltaMs);
        var repeated = new ReceiverLatencyMonitor();
        Warm(repeated);
        Assert.Null(repeated.Observe(Reading(7, 400), 1, 500, 8000, 1000).DeltaMs);
        var stalled = new ReceiverLatencyMonitor();
        Warm(stalled);
        Assert.Null(Observe(stalled, 11, 400).DeltaMs);
    }

    [Fact]
    public void GroupSamplerIsolatesMembersAndRestartsAfterDelayChangeOrReconnect()
    {
        var first = new TheaterStreamingDiagnosticThrottle();
        var second = new TheaterStreamingDiagnosticThrottle();
        ReceiverLatencyObservation Sample(TheaterStreamingDiagnosticThrottle sampler, int n, int value, int delay = 500)
        {
            var status = new CastStatus(DesktopCastState.Casting, "playing", Diagnostics: Reading(n, value));
            Assert.True(sampler.TrySample(status, n * 1000, 1000, delay, out _, out var logged, out var result));
            Assert.Same(status, logged);
            return result;
        }
        for (var i = 1; i <= 7; i++)
        {
            Sample(first, i, 200);
            Sample(second, i, 500);
        }
        Assert.Equal(0, Sample(second, 8, 500).DeltaMs);
        Assert.Equal(100, Sample(first, 8, 300).DeltaMs);
        Assert.Equal(ReceiverLatencyTrend.Warming, Sample(first, 9, 300, 600).Trend);
        Assert.False(second.TrySample(new(DesktopCastState.Reconnecting, "retry"), 8500, 1000, out _));
        Assert.Equal(ReceiverLatencyTrend.Warming, Sample(second, 9, 500).Trend);
        Assert.Contains("receiverBaselineId=0", Sample(second, 10, 500).ToString());
    }

    private static ReceiverLatencyObservation Warm(ReceiverLatencyMonitor monitor)
    {
        int[] values = [300, 260, 301, 1000, 20, 299, 300];
        for (var i = 0; i < 6; i++)
            Assert.Equal(ReceiverLatencyTrend.Warming, Observe(monitor, i + 1, values[i]).Trend);
        return Observe(monitor, 7, values[6]);
    }

    private static ReceiverLatencyObservation Observe(ReceiverLatencyMonitor monitor, int n, int? value, double? age = 100) =>
        monitor.Observe(Reading(n, value, age), 1, 500, n * 1000, 1000);

    private static MiPlayCastDiagnostics Reading(int n, int? value, double? age = 100) =>
        new(MiPlayCastState.Streaming, "playing", AccessUnits: n * 50,
            ReceiverReportedLatencyMilliseconds: value, ReceiverReportAgeMilliseconds: age,
            ReceiverReportedRtpPacketCount: n * 60);
}
