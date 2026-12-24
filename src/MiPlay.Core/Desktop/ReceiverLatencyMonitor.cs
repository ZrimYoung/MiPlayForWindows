using DLNACast.Core.MiPlay;

namespace MiPlay.Desktop.Services;

internal enum ReceiverLatencyTrend { Unavailable, Warming, Tracking, High, Low }

internal readonly record struct ReceiverLatencyObservation(ReceiverLatencyTrend Trend, long BaselineId = 0,
    int? BaselineMs = null, int? DeltaMs = null)
{
    public override string ToString() => FormattableString.Invariant(
        $";receiverTrend={Trend};receiverBaselineId={BaselineId};receiverBaselineMs={BaselineMs};receiverDeltaMs={DeltaMs}");
}

/// <summary>Per-member VIDEO_LATENCY telemetry, sampled under the diagnostic throttle lock.
/// The receiver does not report a hardware playback position. Never feed this into playback control.</summary>
internal sealed class ReceiverLatencyMonitor
{
    private const int WindowSize = 7;
    private const int ThresholdMs = 100;
    private const int ClearMs = 60;
    private const int RequiredReports = 4;
    private readonly int[] window = new int[WindowSize];
    private int count, next, direction, streak;
    private long epoch, lastPackets, lastTicks, baselineId;
    private int delay;
    private int? baseline;

    internal ReceiverLatencyObservation Observe(MiPlayCastDiagnostics reading, long connectionEpoch,
        int delayMilliseconds, long ticks, long frequency)
    {
        if (reading.ReceiverReportedLatencyMilliseconds is not int value || value < 0 ||
            reading.ReceiverReportAgeMilliseconds is not (>= 0 and <= 1000) ||
            reading.ReceiverReportedRtpPacketCount is not long packets || packets <= 0)
        {
            Reset();
            return default;
        }
        if (connectionEpoch != epoch || delayMilliseconds != delay ||
            packets <= lastPackets || ticks - lastTicks > 3 * frequency)
            Reset();
        epoch = connectionEpoch;
        delay = delayMilliseconds;
        lastPackets = packets;
        lastTicks = ticks;

        if (baseline is null)
        {
            window[next] = value;
            next = (next + 1) % WindowSize;
            if (count < WindowSize) count++;
            if (count < WindowSize) return new(ReceiverLatencyTrend.Warming);
            Span<int> sorted = stackalloc int[WindowSize];
            window.AsSpan().CopyTo(sorted);
            sorted.Sort();
            // Accept a steady majority, ignoring up to two isolated outliers.
            int median = sorted[WindowSize / 2], steady = 0;
            foreach (var sample in sorted)
                if (Math.Abs(sample - median) <= 50) steady++;
            if (steady < 5) return new(ReceiverLatencyTrend.Warming);
            baseline = median;
            baselineId++;
        }

        var delta = value - baseline.Value;
        var sign = Math.Sign(delta);
        if (direction != sign || Math.Abs(delta) < ClearMs) streak = 0;
        direction = sign;
        if (Math.Abs(delta) >= ThresholdMs) streak = Math.Min(RequiredReports, streak + 1);
        else if (streak < RequiredReports) streak = 0;
        var trend = streak < RequiredReports ? ReceiverLatencyTrend.Tracking
            : direction > 0 ? ReceiverLatencyTrend.High : ReceiverLatencyTrend.Low;
        return new(trend, baselineId, baseline, delta);
    }

    private void Reset()
    {
        count = next = direction = streak = 0;
        baseline = null;
    }
}
