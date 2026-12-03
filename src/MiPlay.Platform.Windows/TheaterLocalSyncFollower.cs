using System.Diagnostics;
using MiPlay.Core.Audio;

namespace MiPlay.Platform.Windows;

/// <summary>A network presentation estimate on the same 48 kHz source timeline as local output.</summary>
public readonly record struct WindowsTheaterSyncAnchor(double SourceSample, long StopwatchTicks, long Epoch, long PublishedTicks);

public sealed record WindowsTheaterEndpointSyncDiagnostics(long StopwatchTicks, double? PlayedSourceSample,
    bool FollowingReference, long? ReferenceEpoch, double? PhaseErrorMilliseconds, double CorrectionPpm,
    int BufferedFrames, int Underflows, int Reprimes, long SafetyDiscardedFrames,
    int CoarseRealignments, int LastRealignmentFrames);

internal sealed class TheaterLocalSyncFollower
{
    private const int Rate = TheaterAudioBlock.SampleRate;
    private const int AcquisitionReadings = 4;
    private const double AcquisitionSpread = Rate * .008;
    private const double StepThreshold = Rate * .060;
    private long? epoch;
    private int acquisitionCount;
    private bool tracking;
    private double minimumDifference, maximumDifference, summedDifference;
    private double? initialDifference;
    private double filteredError;

    internal long? ReferenceEpoch => epoch;
    internal bool HasBaseline => initialDifference.HasValue;

    internal double? Observe(double? playedSourceSample, long stopwatchTicks, WindowsTheaterSyncAnchor? anchor)
    {
        if (playedSourceSample is not { } played || !double.IsFinite(played) || anchor is not { } reference ||
            !double.IsFinite(reference.SourceSample))
        {
            Suspend();
            return null;
        }
        var age = (stopwatchTicks - reference.PublishedTicks) / (double)Stopwatch.Frequency;
        var presentationDelta = (stopwatchTicks - reference.StopwatchTicks) / (double)Stopwatch.Frequency;
        // Publication must be recent even if the network sample's intended presentation is later.
        if (age is < -.025 or > .5 || presentationDelta is < -3 or > 3)
        {
            Suspend();
            return null;
        }

        if (epoch != reference.Epoch)
        {
            Suspend();
            epoch = reference.Epoch;
        }

        var anticipated = reference.SourceSample + presentationDelta * Rate;
        if (anticipated < 0)
        {
            Suspend();
            return null;
        }
        var difference = anticipated - played;

        if (tracking && Math.Abs(difference - initialDifference!.Value - filteredError) > StepThreshold)
        {
            // A major splice/stall is a phase step. Seek several coherent readings before
            // using it, while retaining the initial alignment for this source coordinate system.
            Suspend();
        }
        if (!tracking)
        {
            if (!TryAcquire(difference, out var average)) return null;
            initialDifference ??= average;
            filteredError = average - initialDifference.Value;
            tracking = true;
        }
        else
        {
            var error = difference - initialDifference!.Value;
            filteredError += (error - filteredError) * .2;
        }
        return filteredError;
    }

    private bool TryAcquire(double difference, out double average)
    {
        if (acquisitionCount == 0 || difference < maximumDifference - AcquisitionSpread ||
            difference > minimumDifference + AcquisitionSpread)
        {
            minimumDifference = maximumDifference = difference;
            summedDifference = 0;
            acquisitionCount = 0;
        }
        minimumDifference = Math.Min(minimumDifference, difference);
        maximumDifference = Math.Max(maximumDifference, difference);
        summedDifference += difference;
        average = summedDifference / ++acquisitionCount;
        return acquisitionCount == AcquisitionReadings;
    }

    internal void Suspend()
    {
        acquisitionCount = 0;
        tracking = false;
    }

    internal void Reset()
    {
        epoch = null;
        Suspend();
        initialDifference = null;
        filteredError = 0;
    }
}

/// <summary>Maps the WASAPI render stream to source PCM, keeping device-only silence out of the mapping.</summary>
internal sealed class TheaterLocalRenderPositions
{
    private const int MaximumSegments = 256;
    private readonly Queue<Segment> segments = new(MaximumSegments);
    private long writtenFrames;

    internal long WrittenFrames => writtenFrames;

    internal void Append(int outputFrames, int quietFrames, int sourceFrames, double firstSourceSample, double rate)
    {
        if (sourceFrames > 0)
        {
            if (segments.Count == MaximumSegments) segments.Dequeue();
            var start = writtenFrames + quietFrames;
            segments.Enqueue(new(start, start + sourceFrames, firstSourceSample, rate));
        }
        writtenFrames += outputFrames;
    }

    internal double? SourceSampleAt(double outputFrame)
    {
        foreach (var segment in segments)
        {
            if (outputFrame < segment.Start) break;
            if (outputFrame < segment.End) return segment.SourceSample + (outputFrame - segment.Start) * segment.Rate;
        }
        return null;
    }

    internal void Invalidate() => segments.Clear();

    private readonly record struct Segment(long Start, long End, double SourceSample, double Rate);
}
