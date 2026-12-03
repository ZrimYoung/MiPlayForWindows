using System.Diagnostics;
using MiPlay.Core.Audio;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Correlates the 48 kHz theater source with the network group's planned presentation time.
/// Both timestamps use the sender's Stopwatch clock. No receiver playback position is implied.
/// </summary>
public sealed record MiPlayTheaterPlaybackReferenceSample(
    long SourceSample,
    long PresentationTimestamp,
    long Epoch,
    long PublishedTimestamp);

/// <summary>Latest live presentation reference for a theater output group.</summary>
public sealed class MiPlayTheaterPlaybackReference
{
    private readonly Lock gate = new();
    private Publisher? active;
    private MiPlayTheaterPlaybackReferenceSample? latest;
    private long epoch;

    public MiPlayTheaterPlaybackReferenceSample? Latest => Volatile.Read(ref latest);

    internal Publisher BeginSession()
    {
        lock (gate)
        {
            var publisher = new Publisher(this);
            Volatile.Write(ref latest, null);
            active = publisher;
            epoch++;
            return publisher;
        }
    }

    internal sealed class Publisher(MiPlayTheaterPlaybackReference owner) : IDisposable
    {
        private long sourceOrigin;
        private ulong projectionOrigin;
        private bool hasProjectionOrigin;
        private long lastAccessUnitIndex = -1;
        private long lastTimeOffsetRevision;

        internal void SetProjectionOrigin(long sourceSample, ulong projectionMicroseconds)
        {
            lock (owner.gate)
            {
                if (owner.active != this || hasProjectionOrigin || sourceSample < 0)
                    return;

                sourceOrigin = sourceSample;
                projectionOrigin = projectionMicroseconds;
                hasProjectionOrigin = true;
            }
        }

        internal void Publish(long accessUnitIndex, ulong projectionMicroseconds,
            MiPlayOutputTimestamp outputTimestamp, ulong timeOffsetMicroseconds,
            long timeOffsetRevision, long publishedTimestamp)
        {
            lock (owner.gate)
            {
                if (owner.active != this || !hasProjectionOrigin || accessUnitIndex <= lastAccessUnitIndex ||
                    projectionMicroseconds < projectionOrigin || timeOffsetRevision < lastTimeOffsetRevision)
                    return;

                // The projection floors each source frame's time to microseconds. Inverting
                // with a ceiling recovers its exact 48 kHz index, including after pre-play drops.
                const ulong microsecondsPerSecond = MiPlayWfdMediaClock.MicrosecondsPerSecond;
                var projectionDelta = (UInt128)(projectionMicroseconds - projectionOrigin);
                var sampleOffset = (projectionDelta * TheaterAudioBlock.SampleRate + microsecondsPerSecond - 1) /
                    microsecondsPerSecond;
                var sourceSample = (UInt128)sourceOrigin + sampleOffset;

                // Match the unwrapped PTS handed to the packetizer, including recovery advance.
                const ulong ptsRate = MiPlayWfdMediaClock.ProgramClockRate;
                var wirePts90Khz = (UInt128)outputTimestamp.PresentationTimestamp90Khz +
                    outputTimestamp.TransportAdvance90Khz;
                var presentationTimestamp = (wirePts90Khz * microsecondsPerSecond +
                    (UInt128)timeOffsetMicroseconds * ptsRate) * (ulong)Stopwatch.Frequency /
                    (ptsRate * microsecondsPerSecond);
                if (sourceSample > long.MaxValue || presentationTimestamp > long.MaxValue)
                    return;

                if (timeOffsetRevision != lastTimeOffsetRevision && lastAccessUnitIndex >= 0)
                    owner.epoch++;
                lastAccessUnitIndex = accessUnitIndex;
                lastTimeOffsetRevision = timeOffsetRevision;
                Volatile.Write(ref owner.latest, new((long)sourceSample, (long)presentationTimestamp,
                    owner.epoch, publishedTimestamp));
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.active != this)
                    return;
                owner.active = null;
                Volatile.Write(ref owner.latest, null);
            }
        }
    }
}
