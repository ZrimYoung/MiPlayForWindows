using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Core.Audio;

namespace MiPlay.Tests;

public sealed class FusionPlaySenderIntegrationTests
{
    [FfmpegFact]
    public Task RealRunnerCompletesEncryptedHandshakeRtspAudioMetadataAndRuntimeControls() =>
        RunScenario(fusion: true, theater: false);

    [FfmpegFact]
    public Task SharedTheaterRouteUsesEncryptedControlAndSurvivesLiveModeChanges() =>
        RunScenario(fusion: true, theater: true);

    [FfmpegFact]
    public Task PlainLegacyReceiverRetainsItsUnencryptedHandshakeAudioAndRuntimeControls() =>
        RunScenario(fusion: false, theater: false);

    private static async Task RunScenario(bool fusion, bool theater)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var receiver = new Receiver(fusion, lifetime.Token);
        var receiverRun = receiver.RunAsync();
        var catalog = new SineCatalog();
        var media = new MiPlayMediaState();
        media.Update(new("Test track", "Test artist", "Test album", "Synthetic player", 60_000, 1000, true));
        var runner = new MiPlayLegacySystemAudioSessionRunner(catalog, mediaState: media)
        {
            ControlConnector = async (_, token) =>
            {
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await client.ConnectAsync(IPAddress.Loopback, receiver.Port, token);
                return client;
            },
        };
        var endpoint = new UpnpServiceEndpoint("test", new("http://192.0.2.10/"),
            new("http://192.0.2.10/"), new("http://192.0.2.10/"));
        var device = new RendererDevice("test", "Synthetic FusionPlay", "test", "Windows PC",
            IPAddress.Parse("192.0.2.10"), new("http://192.0.2.10/"), endpoint, endpoint, null, "");
        var encoderPath = Environment.GetEnvironmentVariable("MIPLAY_TEST_FFMPEG")!;
        var route = AudioChannelRoutes.TheaterMixRoute(0);
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        var reference = new MiPlayTheaterPlaybackReference();
        await using var shared = theater ? await MiPlaySharedAudioSession.StartTheaterAsync(ReadTheaterSamples(scene),
            [route], encoderPath, lifetime.Token, encoderFactory: null, MiPlayProtocolConstants.AacBitRate,
            new Dictionary<AudioChannelRoute, TheaterStereoMix>
            {
                [route] = TheaterStereoMix.DefaultStereo with
                {
                    CinemaMix = new([TheaterChannel.FrontCenter], [TheaterChannel.LowFrequency]),
                },
            }, reference) : null;
        var request = theater
            ? new MiPlaySystemAudioRequest(device, new CaptureSelection.TheaterMix(), encoderPath, route, SharedAudioSession: shared)
            : new MiPlaySystemAudioRequest(device, new CaptureSelection.SystemMix("test", "Sine"), encoderPath);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evidence = new ConcurrentQueue<MiPlayCastDiagnostics>();
        var running = runner.RunAsync(request, () => ready.TrySetResult(), evidence.Enqueue, lifetime.Token);
        async Task Until(Task stage)
        {
            var completed = await Task.WhenAny(stage, running, receiverRun, receiver.Failure.Task).WaitAsync(lifetime.Token);
            await completed;
            Assert.Same(stage, completed);
        }
        try
        {
            await Until(ready.Task);
            await Until(receiver.AudioReceived.Task);
            await Until(receiver.MetadataReceived.Task);
            if (theater)
            {
                var beforeSwitch = Assert.IsType<MiPlayTheaterPlaybackReferenceSample>(reference.Latest);
                var audioAfterSwitch = receiver.WaitForAudioAdvanceAsync(10_000);
                scene.RequestMode(true);
                await Until(audioAfterSwitch);
                Assert.True(reference.Latest is { } afterSwitch && afterSwitch.SourceSample > beforeSwitch.SourceSample);
                Assert.Equal(1, receiver.Commands.Count(command => command.Command == 0));
            }
            Assert.Equal(42, runner.ReceiverVolume);
            await runner.SetReceiverVolumeAsync(37, lifetime.Token);
            await Until(receiver.VolumeNotificationSent.Task);
            // A subsequent command's ACK is an ordered-reader barrier after
            // the independent applied-volume NOTIFY.
            await runner.SetReceiverVolumeAsync(37, lifetime.Token);
            Assert.Equal(37, runner.ReceiverVolume);
            await runner.PauseReceiverAsync(lifetime.Token);
            await runner.ResumeReceiverAsync(lifetime.Token);
            await runner.SetPlaybackDelayAsync(700_000, lifetime.Token);
            // A completed send can precede the synthetic receiver reading the RTSP
            // update. Wait for the receiver's observation before checking its count.
            await Until(receiver.RuntimeOffsetReceived.Task);
            Assert.False(running.IsCompleted);
            if (fusion)
                Assert.Contains(evidence, e => e.ProtocolEvidence?.Contains("controlProfile=FusionPlayEncrypted") == true);
            else
                Assert.DoesNotContain(receiver.Commands, command => command.Encrypted);
            Assert.Contains(receiver.Commands, c => c.Command == 0 && c.Encrypted == fusion);
            Assert.Contains(receiver.Commands, c => c.Command == 4 && c.Encrypted == fusion);
            Assert.Contains(receiver.Commands, c => c.Command == 6 && c.Encrypted == fusion);
            Assert.True(receiver.AudioBytes > 1000);
            Assert.True(receiver.RuntimeTimeOffsetCount > 0);
            Assert.Equal(fusion, receiver.V2QueryObserved);
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            try { await receiverRun.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
        if (theater) Assert.Null(catalog.Capture);
        else Assert.False(catalog.Capture!.IsRunning);
    }

    private static async IAsyncEnumerable<TheaterAudioBlock> ReadTheaterSamples(TheaterPlaybackScene scene,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        const int frames = 960;
        var layout = TheaterAudioBlock.Surround71Layout;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (var firstSample = 0L; await timer.WaitForNextTickAsync(token); firstSample += frames)
        {
            var samples = new float[frames * layout.Count];
            for (var frame = 0; frame < frames; frame++)
            {
                var sample = .4f * MathF.Sin((float)((firstSample + frame) * (320 * Math.PI * 2 / TheaterAudioBlock.SampleRate)));
                samples[frame * layout.Count] = sample;
                samples[frame * layout.Count + 2] = sample * .5f;
            }
            yield return scene.Process(new(firstSample, layout, samples));
        }
    }

    // Source/receiver sockets are exclusively loopback. The production address
    // validator is retained; the internal connector replaces only transport.
    // Responses follow FusionPlay 808171a protocol.rs/media.rs, including its
    // v2-only capability response and absence of first-audiopcm notifications.
    private sealed class Receiver : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationToken token;
        private readonly bool fusion;
        private TcpClient? client;
        private MiPlaySafetyDataSessionCipher? cipher;
        private Task rtsp = Task.CompletedTask;
        private long audioBytes;
        private int runtimeOffsets;
        internal Receiver(bool fusion, CancellationToken token) { this.fusion = fusion; this.token = token; listener.Start(); }
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal long AudioBytes => Interlocked.Read(ref audioBytes);
        internal int RuntimeTimeOffsetCount => Volatile.Read(ref runtimeOffsets);
        internal bool V2QueryObserved { get; private set; }
        internal ConcurrentQueue<(ushort Command, bool Encrypted)> Commands { get; } = new();
        internal TaskCompletionSource AudioReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource MetadataReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource VolumeNotificationSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RuntimeOffsetReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task WaitForAudioAdvanceAsync(int bytes)
        {
            var expected = AudioBytes + bytes;
            while (AudioBytes < expected) await Task.Delay(10, token);
        }

        internal async Task RunAsync()
        {
            client = await listener.AcceptTcpClientAsync(token);
            client.NoDelay = true;
            cipher = FusionControlPeer.CreateReceiverCipher((IPEndPoint)client.Client.RemoteEndPoint!,
                (IPEndPoint)client.Client.LocalEndPoint!);
            var stream = client.GetStream();
            async Task Reply(ushort command, ushort sequence, byte[] payload, bool encrypted = true) =>
                await stream.WriteAsync(FusionPlayControlTests.Frame(command, sequence,
                    fusion && encrypted ? cipher.EncryptVersion1(payload) : payload), token);
            await Reply(0x28, 4, "12345678901234"u8.ToArray(), false);
            var legacyReadySent = false;
            while (!token.IsCancellationRequested)
            {
                var header = new byte[9];
                await stream.ReadExactlyAsync(header, token);
                var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
                Assert.InRange(length, 0u, 4_194_304u);
                var bytes = new byte[9 + length]; header.CopyTo(bytes, 0);
                await stream.ReadExactlyAsync(bytes.AsMemory(9), token);
                var frame = FusionControlPeer.Decode(bytes);
                var encrypted = frame.Payload.AsSpan().StartsWith(new byte[] { 0, 7, 1, 0xe0 });
                if (encrypted)
                {
                    Assert.True(cipher.TryDecryptVersion1(frame.Payload, out var decoded));
                    frame = frame with { Payload = decoded!.Plaintext };
                }
                Commands.Enqueue((frame.Command, encrypted));
                switch (frame.Command)
                {
                    case 0x36: await Reply(0x37, frame.Sequence, "2.1.5071614\0"u8.ToArray(), false); break;
                    case 0x29:
                        await Reply(0x22, 5, [4, (byte)'m', (byte)'o', (byte)'d', (byte)'e', 3, 1], false);
                        await Reply(0x22, 6, MediaInfoNotify(), false);
                        await Reply(0x22, 7, [5, (byte)'s', (byte)'t', (byte)'a', (byte)'t', (byte)'e', 3, 0], false);
                        break;
                    case 0x1e: await Reply(0x1f, frame.Sequence, fusion ? FusionControlPeer.FusionInfo() : FusionControlPeer.CanonicalInfo()); break;
                    case 0x58: await Reply(0x59, frame.Sequence, []); break;
                    case 0x34: await Reply(0x35, frame.Sequence, [0, 0, 0, 0, 1]); break;
                    case 0x0e: await Reply(0x0f, frame.Sequence, [0, 0, 0, 0, 42]); break;
                    case 0x1c: await Reply(0x1d, frame.Sequence, [0, 0, 0, 0, 0]); break;
                    case 0x14: await Reply(0x22, 8, MediaInfoNotify()); break;
                    case 0x1a: await Reply(0x1b, frame.Sequence, []); break;
                    case 0x40: if (fusion) await Reply(0x41, frame.Sequence, []); break;
                    case 0:
                        Assert.Equal(fusion, encrypted);
                        if (fusion) await Reply(1, frame.Sequence, new byte[5]);
                        rtsp = RunRtsp(new Uri(Encoding.UTF8.GetString(frame.Payload).TrimEnd('\0')));
                        break;
                    case 0x12:
                        await Reply(0x13, frame.Sequence, []);
                        if (!fusion && !legacyReadySent)
                        {
                            await Reply(0x22, 11, IntegerNotification("first-audiopcm", 1));
                            await Reply(0x22, 12, IntegerNotification("state", 2));
                            legacyReadySent = true;
                        }
                        Assert.True(MiPlaySetMediaInfoPayloadCodec.TryDecode(frame.Payload, out var metadata));
                        if (metadata!.Title == "Test track" && metadata.Album == "Test album") MetadataReceived.TrySetResult();
                        break;
                    case 0x0c:
                        Assert.True(MiPlaySetVolumePayloadCodec.TryDecode(frame.Payload, out var volume));
                        await Reply(0x0d, frame.Sequence, fusion ? [] : frame.Payload);
                        await Reply(0x22, 10, FusionControlPeer.VolumeNotify((int)volume));
                        VolumeNotificationSent.TrySetResult();
                        break;
                    case 4: await Reply(5, frame.Sequence, []); break;
                    case 6: await Reply(7, frame.Sequence, []); break;
                    case 0x56: await Reply(0x57, frame.Sequence, []); break;
                    case 0x5e: await Reply(0x5f, frame.Sequence, []); break;
                    default: Assert.Fail($"Unexpected source command 0x{frame.Command:X4}"); break;
                }
            }
        }

        private static byte[] MediaInfoNotify() => [11, .. "mediaInfoEx"u8.ToArray(), 0x16, 0, 0, 0, 0];
        private static byte[] IntegerNotification(string name, byte value) =>
            [(byte)name.Length, .. Encoding.ASCII.GetBytes(name), 3, value];
        private async Task RunRtsp(Uri source)
        {
            using var control = new TcpClient { NoDelay = true };
            await control.ConnectAsync(IPAddress.Loopback, source.Port, token);
            await using var stream = control.GetStream();
            using var image = new TcpClient();
            using var audio = new TcpClient();
            var drainingAudio = Task.CompletedTask;
            var presentation = "rtsp://127.0.0.1/wfd1.0/streamid=0";
            var timeOffsetSeen = false;
            async Task Send(string start, string sequence, string body = "", params MiPlayRtspWireHeader[] extra) =>
                await stream.WriteAsync(MiPlayRtspWireMessageCodec.Encode(start,
                    [new("CSeq", sequence), new("Content-Length", body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)), .. extra], Encoding.ASCII.GetBytes(body)), token);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var message = await ReadRtsp(stream, token);
                    var sequence = message.GetHeader("CSeq")!;
                    if (message.StartLine.StartsWith("RTSP/"))
                    {
                        if (sequence == "2")
                            await Send($"PLAY {presentation} RTSP/1.0", "3", "",
                                new MiPlayRtspWireHeader("Session", message.GetHeader("Session")!.Split(';')[0]));
                        continue;
                    }
                    var method = message.StartLine.Split(' ')[0];
                    switch (method)
                    {
                        case "OPTIONS":
                            await Send("RTSP/1.0 200 OK", sequence);
                            await Send("OPTIONS * RTSP/1.0", "1", "", new("Require", "org.wfa.wfd1.0"),
                                new("lib_version", "audio-display-release2.1 2.1.5071614"));
                            break;
                        case "GET_PARAMETER":
                            V2QueryObserved = Encoding.ASCII.GetString(message.Body).Contains("wfd_audio_codecs_v2");
                            Assert.Equal(fusion, V2QueryObserved);
                            await image.ConnectAsync(IPAddress.Loopback, source.Port, token);
                            await audio.ConnectAsync(IPAddress.Loopback, source.Port, token);
                            drainingAudio = DrainAudio(audio.GetStream());
                            var codecs = fusion ? "wfd_audio_codecs_v2: 15 3 3" : "wfd_audio_codecs: AAC 00000001 00";
                            await Send("RTSP/1.0 200 OK", sequence, codecs +
                                "\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n");
                            break;
                        case "SET_PARAMETER":
                            var body = Encoding.ASCII.GetString(message.Body);
                            await Send("RTSP/1.0 200 OK", sequence);
                            if (body.Contains("wfd_trigger_method: SETUP"))
                                await Send($"SETUP {presentation} RTSP/1.0", "2", "", new MiPlayRtspWireHeader("Transport", "RTP/AVP/TCP;interleaved=0-1"));
                            else Assert.Contains("wfd_audio_codecs: AAC 00000001 00", body);
                            break;
                        case "TIME_OFFSET":
                            if (timeOffsetSeen)
                            {
                                Interlocked.Increment(ref runtimeOffsets);
                                RuntimeOffsetReceived.TrySetResult();
                            }
                            timeOffsetSeen = true;
                            await Send("RTSP/1.0 200 OK", sequence);
                            break;
                        default: Assert.Fail($"Unexpected RTSP method {method}"); break;
                    }
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Failure.TrySetException(error);
                throw;
            }
            finally
            {
                audio.Dispose();
                try { await drainingAudio; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (IOException) when (token.IsCancellationRequested) { }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task DrainAudio(Stream stream)
        {
            var buffer = new byte[8192];
            while (!token.IsCancellationRequested)
            {
                var count = await stream.ReadAsync(buffer, token);
                if (count == 0) return;
                if (Interlocked.Add(ref audioBytes, count) > 1000) AudioReceived.TrySetResult();
            }
        }
        private static async Task<MiPlayRtspWireMessage> ReadRtsp(Stream stream, CancellationToken token)
        {
            using var bytes = new MemoryStream();
            var single = new byte[1];
            while (bytes.Length < 64 * 1024)
            {
                await stream.ReadExactlyAsync(single, token);
                bytes.WriteByte(single[0]);
                if (MiPlayRtspWireMessageCodec.TryDecode(bytes.GetBuffer().AsSpan(0, (int)bytes.Length),
                    out var message, out var consumed))
                { Assert.Equal(bytes.Length, consumed); return message!; }
            }
            throw new InvalidDataException("Synthetic RTSP limit exceeded");
        }
        public async ValueTask DisposeAsync()
        {
            client?.Dispose(); listener.Stop();
            try { await rtsp.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException) when (token.IsCancellationRequested) { }
        }
    }

    private sealed class SineCatalog : IAudioSourceCatalog
    {
        internal SineCapture? Capture { get; private set; }
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => Capture = new(selection);
    }
    private sealed class SineCapture(CaptureSelection selection) : IAudioCaptureSource
    {
        private readonly CancellationTokenSource lifetime = new();
        private Task worker = Task.CompletedTask;
        public CaptureSelection Selection => selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; private set; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed;
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            IsRunning = true;
            worker = Task.Run(async () =>
            {
                try
                {
                    long sample = 0;
                    while (!lifetime.IsCancellationRequested)
                    {
                        destination.Write(MiPlayPcmTestTone.CreateFrame(sample, destination.SamplesPerFrame));
                        sample += destination.SamplesPerFrame;
                        Health = new(Health.StartedAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Health.PacketCount + 1);
                        await Task.Delay(TimeSpan.FromMilliseconds(destination.FrameDurationMilliseconds), lifetime.Token);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error) { CaptureFailed?.Invoke(this, error); throw; }
            }, token);
            return Task.CompletedTask;
        }
        public async Task StopAsync() { await lifetime.CancelAsync(); await worker; IsRunning = false; }
        public async ValueTask DisposeAsync() { await StopAsync(); lifetime.Dispose(); }
    }
}
