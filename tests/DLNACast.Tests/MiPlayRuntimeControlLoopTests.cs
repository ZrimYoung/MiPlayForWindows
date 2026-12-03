using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace DLNACast.Tests;

public sealed class MiPlayRuntimeControlLoopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MediaUpdatesShareConnectionWithoutBlockingVolumeAndClearOnPlayerExit(bool shared)
    {
        var state = new MiPlayMediaState();
        // Exercise large cover writes followed by volume, lyrics and track changes
        // on both persistent shared and compatibility command paths.
        var cover = new byte[256 * 1024];
        cover[0] = 0xff; cover[1] = 0xd8; cover[2] = 0xff;
        var media = new MiPlayMediaSnapshot("歌曲", "歌手", "专辑", "QQ 音乐", 200000, 42000, false,
            Convert.ToBase64String(cover));
        state.Update(media);
        await using var harness = await Harness.StartAsync(shared, media: state);
        async Task<MiPlayCommandFrame> Until(ushort command)
        {
            for (var i = 0; i < 12; i++)
            {
                var frame = await harness.Read();
                if (frame.Command == MiPlayProtocolConstants.HeartbeatCommand)
                    await harness.Send(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, frame.Sequence);
                if (frame.Command == command) return frame;
            }
            throw new InvalidOperationException("Expected media command was not sent");
        }
        var first = await Until(0x12);
        Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(first.Payload, out var info));
        Assert.Equal("歌曲", info!.Title); Assert.Equal(media.ArtworkBase64, info.Art);
        // Real receivers can return empty ACKs; no media ACK may block audio or volume.
        await harness.Send(0x13, first.Sequence);
        var playback = await Until(0x5e);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(playback.Payload));
        var position = await Until(0x56);
        Assert.Equal(42000UL, BinaryPrimitives.ReadUInt64BigEndian(position.Payload));
        var volumeTask = harness.ChangeVolume(39);
        var volume = await Until(0x0c);
        await harness.Send(0x0d, volume.Sequence, MiPlayLegacyStatusScalarCodec.Encode(39));
        await volumeTask;
        state.Update(media with { Lyrics = "[00:01.00]Synthetic test line" });
        var lyricUpdate = await Until(0x12);
        Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(lyricUpdate.Payload, out info));
        Assert.Equal("[00:01.00]Synthetic test line", info!.Lyrics);
        Assert.Equal(media.TrackId, info.Id);
        state.Update(media with { Title = "下一首", ArtworkBase64 = "", PositionMilliseconds = 90000, Playing = true });
        var next = await Until(0x12);
        Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(next.Payload, out info));
        Assert.Equal("下一首", info!.Title); Assert.Empty(info.Art); Assert.Equal(39, info.Volume);
        Assert.Equal("", info.Lyrics);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian((await Until(0x5e)).Payload));
        Assert.InRange(BinaryPrimitives.ReadUInt64BigEndian((await Until(0x56)).Payload), 90000UL, 93000UL);
        state.Update(null);
        var cleared = await Until(0x12);
        Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(cleared.Payload, out info));
        Assert.Equal("System Audio", info!.Title); Assert.Empty(info.Album); Assert.Empty(info.Art);
        Assert.Equal("", info.Lyrics);
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64BigEndian((await Until(0x56)).Payload));
        Assert.False(harness.Loop.IsCompleted);
    }

    [Fact]
    public async Task ExplicitReceiverPauseSurvivesSourceChangesAndExpiredMetadataUntilResume()
    {
        var state = new MiPlayMediaState();
        var media = new MiPlayMediaSnapshot("First track", "Artist", "Album", "Apple Music", 200000, 20000, true);
        state.Update(media);
        await using var harness = await Harness.StartAsync(true, media: state);
        AssertMediaState(await harness.ReadMediaTick(), playing: true);

        await harness.ChangeReceiverPlayback(true).WaitAsync(harness.Token);
        await harness.ReadUntil(MiPlayProtocolConstants.PauseCommand);
        AssertMediaState(await harness.ReadMediaTick(), playing: false);

        // New source metadata must not publish DeviceState=2 or media state=2
        // while an explicit receiver pause remains in force.
        media = media with { Title = "Second track", PositionMilliseconds = 30000 };
        state.Update(media);
        var changed = await harness.ReadMediaTick();
        AssertMediaState(changed, playing: false);
        Assert.Contains(changed, f => f.Command == MiPlayProtocolConstants.SetMediaInfoCommand &&
            MiPlaySetMediaInfoPayloadCodec.TryDecode(f.Payload, out var info) && info!.Title == "Second track");
        state.Update(media with { Playing = false });
        AssertMediaState(await harness.ReadMediaTick(), playing: false);
        state.Update(media with { Playing = true });
        AssertMediaState(await harness.ReadMediaTick(), playing: false);

        // Exercise the real six-second snapshot expiry, not just an explicit clear.
        // The system-audio fallback must preserve the local pause as well.
        var expired = false;
        for (var i = 0; i < 8 && !expired; i++)
        {
            var tick = await harness.ReadMediaTick();
            AssertMediaState(tick, playing: false);
            expired = tick.Any(f => f.Command == MiPlayProtocolConstants.SetMediaInfoCommand &&
                MiPlaySetMediaInfoPayloadCodec.TryDecode(f.Payload, out var info) && info!.Title == "System Audio");
        }
        Assert.True(expired);

        state.Update(media with { Title = "After resume", PositionMilliseconds = 70000 });
        var resume = harness.ChangeReceiverPlayback(false);
        await harness.ReadUntil(MiPlayProtocolConstants.ResumeCommand);
        await harness.ReadUntil(MiPlayProtocolConstants.ResumeCommand);
        await resume.WaitAsync(harness.Token);
        var resumed = await harness.ReadMediaTick();
        AssertMediaState(resumed, playing: true);
        Assert.Contains(resumed, f => f.Command == 0x005e && BinaryPrimitives.ReadUInt32BigEndian(f.Payload) == 2);
        Assert.False(harness.Loop.IsCompleted);
    }

    [Fact]
    public async Task SourcePlayerPauseNotificationDoesNotLatchTheNextSourceResume()
    {
        var state = new MiPlayMediaState();
        var media = new MiPlayMediaSnapshot("Track", "Artist", "Album", "QQ Music", 200000, 20000, false);
        state.Update(media);
        await using var harness = await Harness.StartAsync(true, media: state);
        AssertMediaState(await harness.ReadMediaTick(), playing: false);
        await harness.Send(MiPlayProtocolConstants.NotifyCommand, 0x1234, Convert.FromHexString("0573746174650303"));
        for (var i = 0; i < 100 && !harness.ReceiverPaused; i++) await Task.Delay(10, harness.Token);
        Assert.True(harness.ReceiverPaused);

        // The observed state=3 came from normal source media forwarding; it is
        // not a local receiver-pause intent and must not veto player resume.
        state.Update(media with { Playing = true });
        var resumed = await harness.ReadMediaTick();
        AssertMediaState(resumed, playing: true);
        Assert.Contains(resumed, f => f.Command == 0x005e && BinaryPrimitives.ReadUInt32BigEndian(f.Payload) == 2);
        Assert.DoesNotContain(resumed, f => f.Command == MiPlayProtocolConstants.PauseCommand || f.Command == MiPlayProtocolConstants.ResumeCommand);
    }

    private static void AssertMediaState(IReadOnlyList<MiPlayCommandFrame> frames, bool playing)
    {
        foreach (var frame in frames)
        {
            if (frame.Command == MiPlayProtocolConstants.SetMediaInfoCommand)
            {
                Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(frame.Payload, out var info));
                Assert.Equal(playing ? 2 : 3, info!.DeviceState);
            }
            if (frame.Command == 0x005e)
                Assert.Equal(playing ? 2u : 3u, BinaryPrimitives.ReadUInt32BigEndian(frame.Payload));
        }
    }

    [Fact]
    public async Task RecoveredReceiverPauseRestorationDoesNotBroadcastOrChangeSharedCapture()
    {
        var state = new MiPlayMediaState();
        state.Update(new("Track", "Artist", "Album", "Player", 200000, 20000, true));
        await using var harness = await Harness.StartAsync(true, media: state);
        AssertMediaState(await harness.ReadMediaTick(), playing: true);
        var catalog = new ReadyAudioCatalog();
        // Keep startup below its quorum: these two subscribers need real control
        // registration, not an AAC publisher or fake network receiver.
        await using var group = await MiPlaySharedAudioSession.StartAsync(catalog,
            new CaptureSelection.SystemMix("test", "test"), "unused", participantCount: 3,
            cancellationToken: harness.Token, encoderFactory: new QuietEncoderFactory());
        await using var recovered = group.Subscribe(AudioChannelRoute.Stereo);
        await using var healthy = group.Subscribe(AudioChannelRoute.Stereo);
        recovered.RegisterPlaybackControl((request, token) =>
            harness.ChangeReceiverPlayback(request.Command == MiPlaySharedPlaybackControlCommand.Pause));
        var healthyCommands = 0;
        healthy.RegisterPlaybackControl((_, _) => { Interlocked.Increment(ref healthyCommands); return Task.CompletedTask; });
        harness.AttachSharedPlayback(recovered);

        var pause = harness.Runner.RestoreReceiverPauseAsync(true, harness.Token);
        await harness.ReadUntil(MiPlayProtocolConstants.PauseCommand);
        await pause.WaitAsync(harness.Token);
        Assert.True(harness.Runner.ReceiverPaused);
        AssertMediaState(await harness.ReadMediaTick(), playing: false);
        Assert.Equal(0, Volatile.Read(ref healthyCommands));
        Assert.False(catalog.Capture.Stopped);

        var resume = harness.Runner.RestoreReceiverPauseAsync(false, harness.Token);
        await harness.ReadUntil(MiPlayProtocolConstants.ResumeCommand);
        await harness.ReadUntil(MiPlayProtocolConstants.ResumeCommand);
        await resume.WaitAsync(harness.Token);
        AssertMediaState(await harness.ReadMediaTick(), playing: true);
        Assert.Equal(0, Volatile.Read(ref healthyCommands));
        Assert.False(catalog.Capture.Stopped);

        // Verify the same attached group really does receive ordinary global
        // controls, so the absence above proves restoration bypassed fan-out.
        var broadcastPause = harness.Runner.PauseReceiverAsync(harness.Token);
        await harness.ReadUntil(MiPlayProtocolConstants.PauseCommand);
        await broadcastPause.WaitAsync(harness.Token);
        Assert.Equal(1, Volatile.Read(ref healthyCommands));
        Assert.False(catalog.Capture.Stopped);
        Assert.False(harness.Loop.IsCompleted);
    }

    [Fact]
    public async Task VolumeTimeoutPreservesLoopConfirmedVolumeAndPartiallyReadLateReply()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: true);
        var heartbeat = await harness.Read();
        await harness.Send(0x1b, heartbeat.Sequence);
        var first = harness.ChangeVolume(26);
        var initial = await harness.Read();
        await harness.Send(0x0d, initial.Sequence, MiPlayLegacyStatusScalarCodec.Encode(26));
        await first;
        var change = harness.ChangeVolume(57);
        var volume = await harness.Read();
        var lateReply = MiPlayCommandFrameCodec.Encode(0x0d, volume.Sequence, MiPlayLegacyStatusScalarCodec.Encode(57));
        await harness.PeerStream.WriteAsync(lateReply.AsMemory(0, 4), harness.Token);
        await Assert.ThrowsAsync<MiPlayVolumeAcknowledgementTimeoutException>(() => change);
        Assert.False(harness.Loop.IsCompleted);
        Assert.Equal(26, harness.Runner.ReceiverVolume);
        var retry = harness.ChangeVolume(28);
        var next = await harness.Read();
        Assert.Equal((ushort)0x0c, next.Command);
        await harness.PeerStream.WriteAsync(lateReply.AsMemory(4), harness.Token);
        await harness.Send(0x0d, next.Sequence, MiPlayLegacyStatusScalarCodec.Encode(28));
        await retry;
        Assert.Equal(28, harness.Runner.ReceiverVolume);
        Assert.False(harness.Loop.IsCompleted);
    }

    [Fact]
    public async Task SharedLoopKeepsSendingAfterMissingAckAndPreservesFragmentedLateReplies()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: true);
        var firstHeartbeat = await harness.Read();
        Assert.Equal(MiPlayProtocolConstants.HeartbeatCommand, firstHeartbeat.Command);
        Assert.Equal((ushort)16, firstHeartbeat.Sequence);

        // No heartbeat ACK: volume must still be sent and acknowledged now.
        var change = harness.ChangeVolume(27);
        var volume = await harness.Read();
        Assert.Equal(MiPlayProtocolConstants.SetVolumeCommand, volume.Command);
        Assert.Equal((ushort)17, volume.Sequence);
        for (ushort index = 0; index < 32; index++)
        {
            await harness.Send(MiPlayProtocolConstants.NotifyCommand, index, [1]);
        }
        await harness.Send(MiPlayProtocolConstants.SetVolumeAcknowledgementCommand, volume.Sequence, volume.Payload);
        await change.WaitAsync(harness.Token);
        Assert.Equal(27, harness.Runner.ReceiverVolume);

        // Leave an old ACK half-read across the previous three-second limit.
        // The same persistent reader must finish it, without losing framing.
        var oldAck = MiPlayCommandFrameCodec.Encode(
            MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, firstHeartbeat.Sequence, []);
        await harness.PeerStream.WriteAsync(oldAck.AsMemory(0, 4), harness.Token);
        var secondHeartbeat = await harness.Read();
        Assert.Equal(MiPlayProtocolConstants.HeartbeatCommand, secondHeartbeat.Command);
        Assert.Equal((ushort)18, secondHeartbeat.Sequence);
        Assert.False(harness.Loop.IsCompleted);
        await harness.PeerStream.WriteAsync(oldAck.AsMemory(4), harness.Token);
        await harness.Send(MiPlayProtocolConstants.HeartbeatCommand, 0xabcd);
        var reply = await harness.Read();
        Assert.Equal(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, reply.Command);
        Assert.Equal((ushort)0xabcd, reply.Sequence);
        Assert.Empty(reply.Payload);

        var nextChange = harness.ChangeVolume(28);
        var nextVolume = await harness.Read();
        Assert.Equal((ushort)19, nextVolume.Sequence);
        await harness.Send(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, secondHeartbeat.Sequence);
        await harness.Send(MiPlayProtocolConstants.SetVolumeAcknowledgementCommand, nextVolume.Sequence, nextVolume.Payload);
        await nextChange.WaitAsync(harness.Token);
        Assert.Equal(28, harness.Runner.ReceiverVolume);
    }

    [Fact]
    public async Task LegacySingleSpeakerStillRequiresTheIndividualHeartbeatAck()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: false);
        var heartbeat = await harness.Read();
        Assert.Equal(MiPlayProtocolConstants.HeartbeatCommand, heartbeat.Command);
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => harness.Loop.WaitAsync(harness.Token));
        Assert.Contains("0x001A sequence 0x0010 was not acknowledged", exception.Message);
    }

    [Fact]
    public async Task SocketClosureWhileTheWriterIsIdleIsObservedByThePersistentReader()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: true);
        await harness.Read();
        harness.Peer.Dispose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => harness.Loop.WaitAsync(harness.Token));
    }

    [Fact]
    public async Task RealFifteenSecondInactivityWindowStillEndsAnUnresponsiveConnection()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: true);
        var started = Stopwatch.GetTimestamp();
        await harness.Read();
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => harness.Loop.WaitAsync(harness.Token));
        Assert.Contains("fifteen seconds", exception.Message);
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(14));
    }

    [Fact]
    public async Task ReadOnlyQueriesObserveVolumeAndGroupWithoutRestartingOrWaitingForMissingReplies()
    {
        await using var harness = await Harness.StartAsync(tabletHeartbeat: true, observe: true);
        var heartbeat = await harness.Read();
        await harness.Send(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, heartbeat.Sequence);
        var volume = await harness.Read();
        Assert.Equal((ushort)0x000e, volume.Command);
        await harness.Send(0x000f, volume.Sequence, MiPlayLegacyStatusScalarCodec.Encode(47));
        var identity = await harness.Read();
        Assert.Equal((ushort)0x001e, identity.Command);
        await harness.Send(0x001f, identity.Sequence, MiPlayLegacyDeviceInfoPayloadCodec.Encode(new Dictionary<string, string> {
            ["miName"] = "Art L", ["groupId"] = "pair", ["groupName"] = "Stereo", ["channel"] = "left"
        }));
        for (var i = 0; i < 50 && harness.Runner.ReceiverIdentity is null; i++) await Task.Delay(10);
        Assert.Equal(47, harness.Runner.ReceiverVolume);
        Assert.Equal("pair", harness.Runner.ReceiverIdentity?.GroupId);
        var missing = await harness.Read();
        Assert.Equal((ushort)0x000e, missing.Command); // Deliberately do not acknowledge this read.
        var next = await harness.Read();
        Assert.Contains(next.Command, new ushort[] { MiPlayProtocolConstants.GetVolumeCommand, MiPlayProtocolConstants.HeartbeatCommand });
        Assert.False(harness.Loop.IsCompleted);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public CancellationTokenSource Lifetime { get; } = new(TimeSpan.FromSeconds(25));
        public CancellationToken Token => Lifetime.Token;
        public TcpClient Source { get; }
        public TcpClient Peer { get; }
        public NetworkStream PeerStream => Peer.GetStream();
        public MiPlayLegacySystemAudioSessionRunner Runner { get; }
        public Task Loop { get; }
        private readonly object volume;
        private readonly object playback;
        private readonly MiPlayControlConnection connection;
        public bool ReceiverPaused => (bool)playback.GetType().GetProperty("ReceiverPaused")!.GetValue(playback)!;

        private Harness(TcpClient source, TcpClient peer, bool tabletHeartbeat, bool observe, MiPlayMediaState? media)
        {
            Runner = new(new UnusedAudioCatalog(), observeReceiverState: observe, mediaState: media);
            Source = source;
            Peer = peer;
            connection = new(source.GetStream(), (IPEndPoint)source.Client.LocalEndPoint!,
                (IPEndPoint)source.Client.RemoteEndPoint!);
            var runnerType = typeof(MiPlayLegacySystemAudioSessionRunner);
            object CreateNested(string name) => Activator.CreateInstance(
                runnerType.GetNestedType(name, BindingFlags.NonPublic)!, nonPublic: true)!;
            volume = CreateNested("ActiveVolumeControl");
            playback = CreateNested("ActiveSourcePlaybackControl");
            runnerType.GetField("activeSourcePlaybackControl", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Runner, playback);
            var timeline = CreateNested("ActiveMediaTimeline");
            var run = runnerType.GetMethod("RunRuntimeControlsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Loop = (Task)run.Invoke(Runner,
                [connection, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, volume, playback,
                    new MiPlayRuntimeTimeOffsetControl(), timeline, Token, tabletHeartbeat,
                    (Action<string>)(_ => { }), null, null, null, null, null])!;
        }

        public static async Task<Harness> StartAsync(bool tabletHeartbeat, bool observe = false, MiPlayMediaState? media = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peer = new TcpClient { NoDelay = true };
            await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var source = await listener.AcceptTcpClientAsync();
            source.NoDelay = true;
            return new(source, peer, tabletHeartbeat, observe, media);
        }

        public Task ChangeVolume(int value) => (Task)volume.GetType().GetMethod("EnqueueAsync")!
            .Invoke(volume, [value, Token])!;

        public void AttachSharedPlayback(MiPlaySharedAudioSession.MiPlaySharedAudioSubscription subscription) =>
            typeof(MiPlayLegacySystemAudioSessionRunner)
                .GetField("activeSharedPlaybackSubscription", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Runner, subscription);

        public Task ChangeReceiverPlayback(bool paused)
        {
            var commandType = typeof(MiPlayLegacySystemAudioSessionRunner).GetNestedType("SourcePlaybackCommand", BindingFlags.NonPublic)!;
            var method = playback.GetType().GetMethod("EnqueueAsync", [commandType, typeof(CancellationToken)])!;
            return (Task)method.Invoke(playback, [Enum.Parse(commandType, paused ? "PauseReceiver" : "ResumeReceiver"), Token])!;
        }

        public async Task<MiPlayCommandFrame> ReadUntil(ushort command)
        {
            for (var i = 0; i < 32; i++)
            {
                var frame = await Read();
                if (frame.Command == MiPlayProtocolConstants.HeartbeatCommand)
                    await Send(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, frame.Sequence);
                if (frame.Command == command) return frame;
            }
            throw new InvalidOperationException($"Command 0x{command:X4} was not sent.");
        }

        public async Task<IReadOnlyList<MiPlayCommandFrame>> ReadMediaTick()
        {
            var frames = new List<MiPlayCommandFrame>();
            for (var i = 0; i < 32; i++)
            {
                var frame = await Read();
                if (frame.Command == MiPlayProtocolConstants.HeartbeatCommand)
                    await Send(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand, frame.Sequence);
                frames.Add(frame);
                if (frame.Command == 0x0056) return frames;
            }
            throw new InvalidOperationException("The runtime media-position update was not sent.");
        }

        public async Task<MiPlayCommandFrame> Read()
        {
            var header = new byte[9];
            await PeerStream.ReadExactlyAsync(header, Token);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
            Assert.InRange(length, 0u, (uint)MiPlayCommandFrameCodec.MaximumPayloadLength);
            var frameBytes = new byte[header.Length + length];
            header.CopyTo(frameBytes, 0);
            await PeerStream.ReadExactlyAsync(frameBytes.AsMemory(9), Token);
            Assert.True(MiPlayCommandFrameCodec.TryDecode(frameBytes, out var frame, out var consumed));
            Assert.Equal(frameBytes.Length, consumed);
            return Assert.IsType<MiPlayCommandFrame>(frame);
        }

        public Task Send(ushort command, ushort sequence, byte[]? payload = null) =>
            PeerStream.WriteAsync(MiPlayCommandFrameCodec.Encode(command, sequence, payload ?? []), Token).AsTask();

        public async ValueTask DisposeAsync()
        {
            Lifetime.Cancel();
            try { await Loop; }
            catch { /* Assertions above own the expected failure. Always drain the loop before closing sockets. */ }
            await connection.DisposeAsync();
            Source.Dispose();
            Peer.Dispose();
            Lifetime.Dispose();
        }
    }

    private sealed class UnusedAudioCatalog : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new NotSupportedException();
    }

    private sealed class ReadyAudioCatalog : IAudioSourceCatalog
    {
        public ReadyCapture Capture { get; } = new();
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => Capture;
    }

    private sealed class ReadyCapture : IAudioCaptureSource
    {
        public bool Stopped;
        public CaptureSelection Selection => new CaptureSelection.SystemMix("test", "test");
        public bool IsRunning => !Stopped;
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            var frame = new byte[destination.FrameByteCount];
            for (var i = 0; i < 32; i++) destination.Write(frame, 1_000_000UL + (ulong)i * 21_333);
            return Task.CompletedTask;
        }
        public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Stopped = true; return ValueTask.CompletedTask; }
    }

    private sealed class QuietEncoderFactory : IAacEncoderFactory
    {
        public IAacEncoder Start(string ffmpegPath, int bitrate) => new QuietEncoder();
    }

    private sealed class QuietEncoder : IAacEncoder
    {
        public ValueTask WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask CompleteInputAsync(CancellationToken token) => ValueTask.CompletedTask;
        public async ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
