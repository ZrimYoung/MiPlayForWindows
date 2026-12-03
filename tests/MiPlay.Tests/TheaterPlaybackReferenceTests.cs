using System.Diagnostics;
using DLNACast.Core.MiPlay;

namespace MiPlay.Tests;

public sealed class TheaterPlaybackReferenceTests
{
    [Fact]
    public void ProjectsFirstLivePacketFromItsSourceSampleAndActualWireTimestamp()
    {
        var reference = new MiPlayTheaterPlaybackReference();
        using var publisher = reference.BeginSession();
        const long firstSourceSample = 98_765;
        const ulong projectionOrigin = 9_000_000;
        const long sentAt = 10;
        var timestamp = new MiPlayOutputTimestamp(900_000, 0, false, 0, 0, TransportAdvance90Khz: 9_000);

        publisher.Publish(0, projectionOrigin, timestamp, 775_000, 0, sentAt);
        Assert.Null(reference.Latest);

        publisher.SetProjectionOrigin(firstSourceSample, projectionOrigin);
        // The first live packet follows two dropped pre-play AAC packets. The projection
        // floors 2048 source frames to 42,666 us before it reaches the network sender.
        publisher.Publish(0, projectionOrigin + 42_666, timestamp, 775_000, 0, sentAt);

        var live = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);
        Assert.Equal(firstSourceSample + 2_048, live.SourceSample);
        Assert.Equal(87 * Stopwatch.Frequency / 8, live.PresentationTimestamp);
        Assert.Equal(sentAt, live.PublishedTimestamp);
    }

    [Fact]
    public void DiscardsOldOrInvalidPacketsWithoutChangingThePublishedReference()
    {
        var reference = new MiPlayTheaterPlaybackReference();
        using var publisher = reference.BeginSession();
        publisher.SetProjectionOrigin(0, 8_000_000);

        Publish(publisher, 1, 8_000_000, offsetRevision: 1);
        var first = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);

        Publish(publisher, 1, 8_021_333, offsetRevision: 1);
        Publish(publisher, 0, 8_021_333, offsetRevision: 1);
        Publish(publisher, 2, 7_999_999, offsetRevision: 1);
        Publish(publisher, 2, 8_021_333, offsetRevision: 0);
        Assert.Same(first, reference.Latest);

        Publish(publisher, 2, 8_021_333, offsetRevision: 1);
        var next = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);
        Assert.Equal(1_024, next.SourceSample);
        Assert.Equal(first.Epoch, next.Epoch);

        Publish(publisher, 3, 8_042_666, offsetRevision: 2);
        var adjusted = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);
        Assert.Equal(2_048, adjusted.SourceSample);
        Assert.True(adjusted.Epoch > next.Epoch);
        Assert.True(adjusted.PresentationTimestamp > next.PresentationTimestamp);

        Publish(publisher, 4, 8_064_000, offsetRevision: 1);
        Assert.Same(adjusted, reference.Latest);
    }

    [Fact]
    public void NewGroupSessionRejectsThePriorPublisherEvenAfterItDisposes()
    {
        var reference = new MiPlayTheaterPlaybackReference();
        using var previous = reference.BeginSession();
        previous.SetProjectionOrigin(0, 8_000_000);
        Publish(previous, 0, 8_000_000, offsetRevision: 2);
        var previousEpoch = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest).Epoch;

        using var replacement = reference.BeginSession();
        Assert.Null(reference.Latest);
        replacement.SetProjectionOrigin(40_000, 8_000_000);
        Publish(replacement, 0, 8_000_000, offsetRevision: 0);
        var newSession = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);
        Assert.Equal(40_000, newSession.SourceSample);
        Assert.True(newSession.Epoch > previousEpoch);

        Publish(previous, 1, 8_021_333, offsetRevision: 2);
        previous.Dispose();
        Assert.Same(newSession, reference.Latest);

        replacement.Dispose();
        Assert.Null(reference.Latest);
    }

    private static void Publish(MiPlayTheaterPlaybackReference.Publisher publisher, long index,
        ulong projectionMicroseconds, long offsetRevision)
    {
        var timestamp = new MiPlayOutputTimestamp(900_000 + (ulong)index * 1_920, 0, false, 0, 0);
        publisher.Publish(index, projectionMicroseconds, timestamp, 750_000 + (ulong)offsetRevision * 10_000,
            offsetRevision, 100 + index);
    }
}
