using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;

namespace DLNACast.Tests;

public sealed class MiPlayDynamicLateJoinReplayTests
{
    [Fact]
    public void JoiningAfterACompletedTransportRecoveryUsesTheFoundersMediaPosition()
    {
        var timeline = new MiPlaySharedOutputTimeline();
        var founder = new MiPlayWfdAudioPacketizer();
        var bytes = MiPlayAdtsStreamParserTests.CreateMpeg4AccessUnit(682, 0x5a);
        var initial = timeline.GetTimestamp(0, 1_000_000);
        Assert.Single(founder.PacketizeSharedAccessUnit(bytes, initial));
        var recovery = timeline.RecoverAfterSend(0, 1_500_000);
        Assert.Equal(45_000U, recovery);
        founder.AdvanceTimeline90Khz(recovery);

        var after = timeline.GetTimestamp(1, 1_521_333);
        var existing = Assert.Single(founder.PacketizeSharedAccessUnit(bytes, after));
        var joining = new MiPlayWfdAudioPacketizer();
        var newcomer = Assert.Single(joining.PacketizeSharedAccessUnit(bytes, after));
        Assert.Equal(existing.Timestamp90Khz, newcomer.Timestamp90Khz);
        Assert.Equal(founder.NextMediaPosition90Khz, joining.NextMediaPosition90Khz);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneSecondHistoryFeedsANewSenderBeforeTheNextSharedLiveBoundary(bool recoverDuringHistory)
    {
        var broadcast = new MiPlaySharedAccessUnitBroadcast(3);
        var sends = new MiPlaySharedSendCompletionCoordinator(3);
        var timeline = new MiPlaySharedOutputTimeline();
        var first = broadcast.Register(AudioChannelRoute.Stereo);
        var second = broadcast.Register(AudioChannelRoute.Stereo);
        var firstSend = sends.Register();
        var secondSend = sends.Register();
        var firstPacketizer = new MiPlayWfdAudioPacketizer();
        var secondPacketizer = new MiPlayWfdAudioPacketizer();
        var source = MiPlayAdtsStreamParserTests.CreateMpeg4AccessUnit(682, 0x5a);
        var originalTimestamps = new Dictionary<long, uint>();

        for (var index = 0; index < 100; index++)
        {
            var publish = broadcast.PublishAsync(
                StereoFrame(source, index),
                CancellationToken.None);
            var frames = await Task.WhenAll(
                broadcast.ReadIndexedAsync(first, CancellationToken.None).AsTask(),
                broadcast.ReadIndexedAsync(second, CancellationToken.None).AsTask());
            await publish;

            var output = timeline.GetTimestamp(
                index,
                5_000_000 + MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(index) +
                (recoverDuringHistory && index > 60 ? 500_000UL : 0));
            var firstPacket = Assert.Single(firstPacketizer.PacketizeSharedAccessUnit(frames[0].AccessUnit.Bytes, output));
            var secondPacket = Assert.Single(secondPacketizer.PacketizeSharedAccessUnit(frames[1].AccessUnit.Bytes, output));
            Assert.Equal(firstPacket.WireFrame, secondPacket.WireFrame);
            originalTimestamps[index] = firstPacket.Timestamp90Khz;
            if (recoverDuringHistory && index == 60)
            {
                var advance = timeline.RecoverAfterSend(index,
                    5_500_000 + MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(index));
                Assert.Equal(45_000U, advance);
                firstPacketizer.AdvanceTimeline90Khz(advance);
                secondPacketizer.AdvanceTimeline90Khz(advance);
            }

            await Task.WhenAll(
                Complete(sends, firstSend, index, 1_000_000 + index * 21_333),
                Complete(sends, secondSend, index, 1_000_100 + index * 21_333));
        }

        var history = await broadcast.SnapshotHistoryAsync(
            AudioChannelRoute.Stereo,
            MiPlaySharedStartupAccessUnitBuffer.LateJoinRequiredAccessUnitCount,
            CancellationToken.None);
        Assert.Equal(53, history[0].AccessUnitIndex);
        Assert.Equal(99, history[^1].AccessUnitIndex);

        var latePacketizer = new MiPlayWfdAudioPacketizer();
        MiPlayWfdAudioPacket? lastReplayPacket = null;
        foreach (var replay in history)
        {
            var output = timeline.GetTimestamp(replay.AccessUnitIndex, 99_000_000);
            lastReplayPacket = Assert.Single(latePacketizer.PacketizeSharedAccessUnit(replay.AccessUnit.Bytes, output));
            Assert.Equal(originalTimestamps[replay.AccessUnitIndex], lastReplayPacket.Timestamp90Khz);
        }

        MiPlaySharedSendParticipant lateSend = default;
        var late = broadcast.Register(
            AudioChannelRoute.Stereo,
            joinIndex => lateSend = sends.Register(joinIndex));
        Assert.Equal(100, late.StartAccessUnitIndex);
        var firstNextSequence = firstPacketizer.NextSequenceNumber;
        var secondNextSequence = secondPacketizer.NextSequenceNumber;

        var livePublish = broadcast.PublishAsync(
            StereoFrame(source, 100),
            CancellationToken.None);
        var liveFrames = await Task.WhenAll(
            broadcast.ReadIndexedAsync(first, CancellationToken.None).AsTask(),
            broadcast.ReadIndexedAsync(second, CancellationToken.None).AsTask(),
            broadcast.ReadIndexedAsync(late, CancellationToken.None).AsTask());
        await livePublish;
        var liveOutput = timeline.GetTimestamp(
            100,
            5_000_000 + MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(100) +
            (recoverDuringHistory ? 500_000UL : 0));
        var firstLive = Assert.Single(firstPacketizer.PacketizeSharedAccessUnit(liveFrames[0].AccessUnit.Bytes, liveOutput));
        var secondLive = Assert.Single(secondPacketizer.PacketizeSharedAccessUnit(liveFrames[1].AccessUnit.Bytes, liveOutput));
        var lateLive = Assert.Single(latePacketizer.PacketizeSharedAccessUnit(liveFrames[2].AccessUnit.Bytes, liveOutput));

        Assert.NotNull(lastReplayPacket);
        Assert.Equal(unchecked((ushort)(lastReplayPacket.SequenceNumber + 1)), lateLive.SequenceNumber);
        Assert.Equal(firstLive.Timestamp90Khz, lateLive.Timestamp90Khz);
        Assert.Equal(secondLive.Timestamp90Khz, lateLive.Timestamp90Khz);
        Assert.NotEqual(firstLive.SequenceNumber, lateLive.SequenceNumber);
        Assert.Equal(firstNextSequence, firstLive.SequenceNumber);
        Assert.Equal(secondNextSequence, secondLive.SequenceNumber);
        Assert.All(liveFrames, frame => Assert.True(frame.ParticipatesInSendBarrier));

        var completed = await Task.WhenAll(
            Complete(sends, firstSend, 100, 3_133_300),
            Complete(sends, secondSend, 100, 3_133_400),
            Complete(sends, lateSend, 100, 3_133_500));
        Assert.All(completed, value => Assert.Equal(0.2, value.SendCompletionSkewMilliseconds, 3));

        // A later recovery must be applied once to both existing and newly joined senders.
        var secondAdvance = timeline.RecoverAfterSend(100,
            5_300_000 + MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(100) +
            (recoverDuringHistory ? 500_000UL : 0));
        foreach (var packetizer in new[] { firstPacketizer, secondPacketizer, latePacketizer })
            packetizer.AdvanceTimeline90Khz(secondAdvance);
        var afterSecondRecovery = timeline.GetTimestamp(101,
            5_300_000 + MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(101) +
            (recoverDuringHistory ? 500_000UL : 0));
        var continued = new[] { firstPacketizer, secondPacketizer, latePacketizer }
            .Select(packetizer => Assert.Single(packetizer.PacketizeSharedAccessUnit(source, afterSecondRecovery))).ToArray();
        Assert.All(continued, packet => Assert.Equal(continued[0].Timestamp90Khz, packet.Timestamp90Khz));
    }

    private static IReadOnlyDictionary<AudioChannelRoute, MiPlayEncodedAccessUnit> StereoFrame(
        byte[] bytes,
        long index) => new Dictionary<AudioChannelRoute, MiPlayEncodedAccessUnit>
        {
            [AudioChannelRoute.Stereo] = new(
                bytes,
                MiPlaySharedOutputTimeline.CalculateEncoderPresentationTimeMicroseconds(index)),
        };

    private static Task<MiPlaySharedSendCompletion> Complete(
        MiPlaySharedSendCompletionCoordinator coordinator,
        MiPlaySharedSendParticipant participant,
        long index,
        long completedAt) => coordinator.SynchronizeAsync(
            participant,
            index,
            completedAt,
            index == 0 ? 0 : MiPlayWfdStartupPacingPlan.NominalAccessUnitMilliseconds,
            mediaStartedAt: 1_000_000,
            stopwatchFrequency: 1_000_000,
            captureTimelineReanchored: false,
            CancellationToken.None);
}
