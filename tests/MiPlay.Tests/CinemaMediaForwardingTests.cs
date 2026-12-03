using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class CinemaMediaForwardingTests
{
    [Fact]
    public async Task CinemaKeepsMediaEnabledAndSyntheticPlaybackMustOptOutExplicitly()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-cinema-media-policy-");
        try
        {
            using var output = new UnusedOutput();
            await using var controller = new DesktopController(output, new EmptyDiscovery(), new(directory.FullName));
            Assert.False(controller.Snapshot.SuppressOrdinaryMedia);
            using (controller.BeginTheaterPlayback())
            {
                Assert.True(controller.Snapshot.TheaterActive);
                Assert.False(controller.Snapshot.SuppressOrdinaryMedia);
                Assert.False(controller.Snapshot.CanChangeAudioSource);
                Assert.Throws<InvalidOperationException>(() => controller.BeginTheaterPlayback());
            }
            Assert.False(controller.Snapshot.TheaterActive);
            using (controller.BeginTheaterPlayback(suppressMedia: true))
            {
                Assert.True(controller.Snapshot.TheaterActive);
                Assert.True(controller.Snapshot.SuppressOrdinaryMedia);
            }
            Assert.False(controller.Snapshot.SuppressOrdinaryMedia);
            using (controller.BeginTheaterPlayback())
                Assert.False(controller.Snapshot.SuppressOrdinaryMedia);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task NativeCinemaSessionsShareSongsCoversProgressAndStateAcrossLateJoinAndReconnect()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-cinema-media-wire-");
        try
        {
            using var output = new UnusedOutput();
            await using var controller = new DesktopController(output, new EmptyDiscovery(), new(directory.FullName));
            using var cinema = controller.BeginTheaterPlayback();
            // Use the production factory used by initial, late-joining and retried
            // TheaterCastGroup members. Drive only its command loop over loopback:
            // no capture, encoder, discovery or external speaker is opened.
            var factory = (Func<ICastSession>)typeof(DesktopController)
                .GetField("theaterSessionFactory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!;
            var initial = new MiPlayMediaSnapshot("曲目 A", "歌手", "专辑", "QQ 音乐", 200000, 42000,
                false, "/9j/AA==", Lyrics: "[00:01.00]第一行");
            controller.UpdateMedia(initial);
            await using var first = await WireSession.StartAsync(factory());
            await first.ExpectMedia(initial);

            var next = initial with { Title = "曲目 B", PositionMilliseconds = 90000, Playing = true,
                ArtworkBase64 = "/9j/AQ==", Lyrics = "" };
            controller.UpdateMedia(next);
            await using (var late = await WireSession.StartAsync(factory()))
            {
                await Task.WhenAll(first.ExpectMedia(next), late.ExpectMedia(next));
                var paused = next with { PositionMilliseconds = 93000, Playing = false,
                    Lyrics = "[00:03.00]迟到的歌词" };
                controller.UpdateMedia(paused);
                await Task.WhenAll(first.ExpectMedia(paused), late.ExpectMedia(paused));
            }

            var reconnected = initial with { Title = "曲目 C", PositionMilliseconds = 7500, ArtworkBase64 = "",
                Lyrics = "[00:07.00]重连后当前曲目" };
            controller.UpdateMedia(reconnected);
            await using var retry = await WireSession.StartAsync(factory());
            await Task.WhenAll(first.ExpectMedia(reconnected, expectState: false), retry.ExpectMedia(reconnected));
            controller.UpdateMedia(null);
            await Task.WhenAll(first.ExpectCleared(), retry.ExpectCleared());
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class WireSession : IAsyncDisposable
    {
        private readonly ICastSession native;
        private readonly TcpClient source, receiver;
        private readonly MiPlayControlConnection control;
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(15));
        private readonly Task loop;
        private NetworkStream Stream => receiver.GetStream();

        private WireSession(ICastSession native, TcpClient source, TcpClient receiver)
        {
            this.native = native;
            this.source = source;
            this.receiver = receiver;
            var transmitter = typeof(NativeCastSession).GetField("transmitter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Assert.IsType<NativeCastSession>(native))!;
            var runner = typeof(MiPlaySystemAudioTransmitter).GetField("runner", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(transmitter)!;
            var type = typeof(MiPlayLegacySystemAudioSessionRunner);
            object Nested(string name) => Activator.CreateInstance(type.GetNestedType(name, BindingFlags.NonPublic)!, true)!;
            control = new(source.GetStream(), (IPEndPoint)source.Client.LocalEndPoint!,
                (IPEndPoint)source.Client.RemoteEndPoint!);
            loop = (Task)type.GetMethod("RunRuntimeControlsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(runner, [control, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
                    Nested("ActiveVolumeControl"), Nested("ActiveSourcePlaybackControl"), new MiPlayRuntimeTimeOffsetControl(),
                    Nested("ActiveMediaTimeline"), lifetime.Token, true, (Action<string>)(_ => { }), null, null, null, null, null])!;
        }

        public static async Task<WireSession> StartAsync(ICastSession native)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var receiver = new TcpClient { NoDelay = true };
            await receiver.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var source = await listener.AcceptTcpClientAsync();
            source.NoDelay = true;
            return new(native, source, receiver);
        }

        public async Task ExpectMedia(MiPlayMediaSnapshot expected, bool expectState = true)
        {
            var frame = await Until(MiPlayProtocolConstants.SetMediaInfoCommand);
            Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(frame.Payload, out var payload));
            Assert.Equal(expected.Title, payload!.Title);
            Assert.Equal(expected.Artist, payload.Artist);
            Assert.Equal(expected.Album, payload.Album);
            Assert.Equal(expected.TrackId, payload.Id);
            Assert.Equal(expected.ArtworkBase64, payload.Art);
            Assert.Equal(expected.Lyrics, payload.Lyrics);
            Assert.Equal(expected.DurationMilliseconds, payload.DurationMilliseconds);
            if (expectState)
                Assert.Equal(expected.Playing ? 2u : 3u, BinaryPrimitives.ReadUInt32BigEndian((await Until(0x5e)).Payload));
            var position = BinaryPrimitives.ReadUInt64BigEndian((await Until(0x56)).Payload);
            Assert.InRange(position, (ulong)expected.PositionMilliseconds,
                (ulong)(expected.PositionMilliseconds + (expected.Playing ? 3000 : 0)));
            Assert.False(loop.IsCompleted);
        }

        public async Task ExpectCleared()
        {
            var frame = await Until(MiPlayProtocolConstants.SetMediaInfoCommand);
            Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(frame.Payload, out var payload));
            Assert.Equal("System Audio", payload!.Title);
            Assert.Empty(payload.Art);
            Assert.Equal("", payload.Lyrics);
            Assert.Equal(0UL, BinaryPrimitives.ReadUInt64BigEndian((await Until(0x56)).Payload));
            Assert.False(loop.IsCompleted);
        }

        private async Task<MiPlayCommandFrame> Until(ushort command)
        {
            for (var index = 0; index < 25; index++)
            {
                var header = new byte[9];
                await Stream.ReadExactlyAsync(header, lifetime.Token);
                var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
                Assert.InRange(size, 0u, (uint)MiPlayCommandFrameCodec.MaximumPayloadLength);
                var bytes = new byte[header.Length + size];
                header.CopyTo(bytes, 0);
                await Stream.ReadExactlyAsync(bytes.AsMemory(9), lifetime.Token);
                Assert.True(MiPlayCommandFrameCodec.TryDecode(bytes, out var frame, out var consumed));
                Assert.Equal(bytes.Length, consumed);
                if (frame!.Command == MiPlayProtocolConstants.HeartbeatCommand)
                    await Stream.WriteAsync(MiPlayCommandFrameCodec.Encode(MiPlayProtocolConstants.HeartbeatAcknowledgementCommand,
                        frame.Sequence, []), lifetime.Token);
                if (frame.Command == command) return frame;
            }
            throw new InvalidOperationException($"Expected command {command:X4} was not received.");
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            try { await loop; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                await control.DisposeAsync();
                source.Dispose();
                receiver.Dispose();
                lifetime.Dispose();
                await native.DisposeAsync();
            }
        }
    }

    private sealed class EmptyDiscovery : ISpeakerDiscovery
    {
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Speaker>>([]);
    }

    private sealed class UnusedOutput : IDesktopAudioPlatform
    {
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => throw new InvalidOperationException("No audio device should open.");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new InvalidOperationException("No capture should open.");
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
}
