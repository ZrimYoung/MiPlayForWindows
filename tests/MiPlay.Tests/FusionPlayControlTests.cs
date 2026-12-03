using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using DLNACast.Core.MiPlay;

namespace MiPlay.Tests;

public sealed class FusionPlayControlTests
{
    [Theory]
    [InlineData(false, "15 3 3", false)]
    [InlineData(true, "15 3 3", true)]
    [InlineData(true, "0 0 0", false)]
    public void V2OnlyCapabilitiesRequireVerifiedFusionProfile(bool fusion, string tuple, bool accepted)
    {
        var session = new MiPlayWfdSourceRtspSession(IPAddress.Parse("192.0.2.20"), 12345, "123456789",
            useFusionPlayProfile: fusion);
        var now = DateTimeOffset.UtcNow;
        session.Start(now);
        byte[] Rtsp(string start, string sequence, string body = "", params MiPlayRtspWireHeader[] extra) =>
            MiPlayRtspWireMessageCodec.Encode(start, [new("CSeq", sequence),
                new("Content-Length", body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)), .. extra], Encoding.ASCII.GetBytes(body));
        Assert.True(session.ProcessInbound(Rtsp("RTSP/1.0 200 OK", "1"), now, 0).Accepted);
        var query = session.ProcessInbound(Rtsp("OPTIONS * RTSP/1.0", "1", "",
            new MiPlayRtspWireHeader("Require", "org.wfa.wfd1.0"),
            new MiPlayRtspWireHeader("lib_version", "audio-display-release2.1 2.1.5071614")), now, 0);
        Assert.True(query.Accepted);
        Assert.True(MiPlayRtspWireMessageCodec.TryDecode(query.OutboundMessages[^1], out var request, out _));
        Assert.Equal(fusion, Encoding.ASCII.GetString(request!.Body).Contains("wfd_audio_codecs_v2"));
        var result = session.ProcessInbound(Rtsp("RTSP/1.0 200 OK", "2",
            $"wfd_audio_codecs_v2: {tuple}\r\nwfd_video_formats: none\r\nwfd_client_rtp_ports: RTP/AVP/TCP;interleaved mode=play\r\n"), now, 0);
        Assert.Equal(accepted, result.Accepted);
        if (accepted)
        {
            Assert.True(MiPlayRtspWireMessageCodec.TryDecode(Assert.Single(result.OutboundMessages), out var selection, out _));
            Assert.Contains("wfd_audio_codecs: AAC 00000001 00", Encoding.ASCII.GetString(selection!.Body));
        }
    }

    [Fact]
    public async Task ClearSpeakerTrafficRemainsByteForByteIncludingCombinedWrites()
    {
        await using var peer = new FusionControlPeer();
        var challenge = Frame(0x28, 4, "12345678901234"u8.ToArray());
        peer.Feed(challenge);
        Assert.Equal(challenge, await peer.Connection.ReadAsync(peer.Token));
        var combined = Frame(0x36, 0, "1.0.1123012\0"u8.ToArray())
            .Concat(Frame(0x29, 4, "synthetic"u8.ToArray())).ToArray();
        await peer.Connection.WriteAsync(combined, peer.Token);
        Assert.Equal(combined, await peer.NextWireWrite());
        var clearInfo = Frame(0x1f, 1, FusionControlPeer.CanonicalInfo());
        peer.Feed(clearInfo);
        Assert.Equal(clearInfo, await peer.Connection.ReadAsync(peer.Token));
        Assert.False(peer.Connection.IsEncrypted);
    }

    [Fact]
    public async Task EncryptedProfileNormalizesDeviceInfoAndRetainsBothDirectionIvChains()
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        Assert.Equal("FusionPlayEncrypted", peer.Connection.Profile);
        peer.Reply(0x22, 8, FusionControlPeer.VolumeNotify(42));
        peer.Reply(0x59, 2, []);
        var notify = FusionControlPeer.Decode(await peer.Connection.ReadAsync(peer.Token));
        Assert.Equal(FusionControlPeer.VolumeNotify(42), notify.Payload);
        Assert.Empty(FusionControlPeer.Decode(await peer.Connection.ReadAsync(peer.Token)).Payload);
        await peer.Connection.WriteAsync(Frame(0x58, 3, "{}"u8.ToArray()), peer.Token);
        await peer.Connection.WriteAsync(Frame(0x34, 4, []), peer.Token);
        Assert.Equal("{}"u8.ToArray(), (await peer.NextCommand()).Payload);
        Assert.Empty((await peer.NextCommand()).Payload);
    }

    [Theory]
    [InlineData("2.1.5091615", 0x1f, 1)]
    [InlineData("2.1.5071614", 0x59, 1)]
    [InlineData("2.1.5071614", 0x1f, 2)]
    public async Task UnknownEncryptedDialectOrOutOfOrderFirstReplyIsRejected(string version, int command, int sequence)
    {
        await using var peer = new FusionControlPeer();
        peer.Feed(Frame(0x37, 0, Encoding.ASCII.GetBytes(version + "\0")));
        await peer.Connection.ReadAsync(peer.Token);
        peer.Reply((ushort)command, (ushort)sequence, FusionControlPeer.FusionInfo());
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Connection.ReadAsync(peer.Token));
        Assert.False(peer.Connection.IsEncrypted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedOrCorruptedEncryptedIdentityIsRejected(bool corruptCiphertext)
    {
        await using var peer = new FusionControlPeer();
        peer.Feed(Frame(0x37, 0, "2.1.5071614\0"u8.ToArray()));
        await peer.Connection.ReadAsync(peer.Token);
        var encrypted = peer.Encrypt(corruptCiphertext ? FusionControlPeer.FusionInfo() : [0, 1, 0x55, 5, 65]);
        if (corruptCiphertext) encrypted[^1] ^= 0x80;
        peer.Feed(Frame(0x1f, 1, encrypted));
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Connection.ReadAsync(peer.Token));
    }

    [Fact]
    public async Task ClearDowngradeIsRejectedAfterEncryptionWasEstablished()
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        peer.Feed(Frame(0x59, 2, []));
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Connection.ReadAsync(peer.Token));
    }

    [Fact]
    public async Task PlaybackSourceAckIsConsumedAndOpenAckIsValidatedAndForwarded()
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        await peer.Connection.WriteAsync(Frame(0x40, 13, "{}"u8.ToArray()), peer.Token);
        await peer.Connection.WriteAsync(Frame(0, 14, "wfd://192.0.2.20:1234\0"u8.ToArray()), peer.Token);
        Assert.Equal((ushort)0x40, (await peer.NextCommand()).Command);
        Assert.Equal((ushort)0, (await peer.NextCommand()).Command);
        peer.Reply(0x41, 13, []);
        peer.Reply(0x01, 14, new byte[5]);
        Assert.Equal(Frame(0x01, 14, new byte[5]), await peer.Connection.ReadAsync(peer.Token));
        peer.Reply(0x01, 14, new byte[5]);
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Connection.ReadAsync(peer.Token));
    }

    [Theory]
    [InlineData(15, 0)]
    [InlineData(14, 1)]
    public async Task WrongOpenSequenceOrFailureStatusIsRejected(int sequence, byte status)
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        await peer.Connection.WriteAsync(Frame(0, 14, []), peer.Token);
        peer.Reply(1, (ushort)sequence, [status, 0, 0, 0, 0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => peer.Connection.ReadAsync(peer.Token));
    }

    [Fact]
    public async Task ConcurrentWritersPreserveCipherOrderingAndCancellationClosesPendingReads()
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        await Task.WhenAll(Enumerable.Range(16, 32).Select(sequence =>
            peer.Connection.WriteAsync(Frame(0x1a, (ushort)sequence, []), peer.Token)));
        var seen = new HashSet<ushort>();
        for (var index = 0; index < 32; index++)
            Assert.True(seen.Add((await peer.NextCommand()).Sequence));
        using var readCancellation = new CancellationTokenSource();
        var read = peer.Connection.ReadAsync(readCancellation.Token);
        await readCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await peer.Connection.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => peer.Connection.ReadAsync(peer.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcknowledgementReadinessRequiresBothCommandsWithoutClaimingPcm(bool reverseOrder)
    {
        var session = new MiPlayLegacyPostOpenPlaybackSession(
            MiPlaySetMediaInfoPayloadCodec.CreateWindowsSystemAudio(60_000, "Test"), true);
        session.Start();
        var open = Frame(1, 14, new byte[5]);
        var media = Frame(0x13, 15, []);
        Assert.True(session.ProcessInbound(reverseOrder ? media : open).Accepted);
        Assert.Equal(MiPlayLegacyPostOpenPlaybackPhase.AwaitingReceiverPlaybackReadiness, session.Phase);
        Assert.True(session.ProcessInbound(reverseOrder ? open : media).Accepted);
        Assert.Equal(MiPlayLegacyPostOpenPlaybackPhase.Playing, session.Phase);
        Assert.False(session.FirstAudioPcmObserved);
        Assert.Null(session.ReceiverState);
    }

    [Fact]
    public async Task EncryptedVolumeUsesStatusAckAndActualReceiverNotification()
    {
        await using var peer = new FusionControlPeer();
        await peer.Activate();
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new MiPlayReceiverStateObserver(value => observed.TrySetResult(value), _ => { });
        await using var runtime = new MiPlaySharedRuntimeControlChannel(
            peer.Connection.ReadAsync, peer.Connection.WriteAsync, _ => { }, peer.Token,
            responseReceived: observer.Receive, allowStatusOnlyVolumeAcknowledgement: true);
        var command = new MiPlayLegacyRuntimeControlSequence().PrepareSetVolume(42);
        var changing = runtime.ExecuteAsync(command, peer.Token);
        Assert.Equal(command.Payload, (await peer.NextCommand()).Payload);
        peer.Reply(command.AcknowledgementCommand, (ushort)(command.Sequence + 1), []);
        peer.Reply(0x22, 9, FusionControlPeer.VolumeNotify(41));
        Assert.Equal(41, await observed.Task.WaitAsync(peer.Token));
        Assert.False(changing.IsCompleted);
        peer.Reply(command.AcknowledgementCommand, command.Sequence, []);
        await changing.WaitAsync(peer.Token);
        Assert.False(runtime.Completion.IsCompleted);
        Assert.False(MiPlayLegacyRuntimeControlSequence.IsExpectedAcknowledgement(command,
            new(command.AcknowledgementCommand, command.Sequence, [])));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void InvalidVolumeNotificationsDoNotChangeTheLevel(int invalid)
    {
        var changes = 0;
        var observer = new MiPlayReceiverStateObserver(_ => changes++, _ => { });
        observer.Receive(new(0x22, 8, FusionControlPeer.VolumeNotify(invalid)));
        observer.Receive(new(0x22, 9, FusionControlPeer.VolumeNotify(42).Concat(new byte[] { 0 }).ToArray()));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void AppliedVolumeNotificationSupersedesAnOlderInFlightQuery()
    {
        var changes = new List<int>();
        var observer = new MiPlayReceiverStateObserver(changes.Add, _ => { });
        observer.ExpectVolume(42);
        observer.Receive(new(0x22, 8, FusionControlPeer.VolumeNotify(37)));
        observer.Receive(new(0x0f, 42, MiPlayLegacyStatusScalarCodec.Encode(50)));
        Assert.Equal(new[] { 37 }, changes);
        observer.ExpectVolume(43);
        observer.Receive(new(0x0f, 43, MiPlayLegacyStatusScalarCodec.Encode(38)));
        Assert.Equal(new[] { 37, 38 }, changes);
    }

    [Fact]
    public void CipherMatchesIndependentReceiverFixture()
    {
        var key = "b0175093fe7e51f8"u8.ToArray();
        var body = "{\n\t\"authMsg\": \"a36d6fd57705e13323c23db0e8a5347c\" \n} \n"u8.ToArray();
        var wrapped = new byte[] { 3, (byte)'c', (byte)'m', (byte)'d', 30, 0, 0, 0, (byte)body.Length }
            .Concat(body).ToArray();
        var expected = Convert.FromHexString("000701E00298A7B4D335105D15B265CB733B043FCA060EBD32BC490D86F63D3F000E225B893C09E9C12AF0F54FB686032A931EA9A2C8D09420B3A2A88A2E767964FEF89395CA9B65C7");
        Assert.Equal(expected, new MiPlaySafetyDataSessionCipher(key, key).EncryptVersion1(wrapped));
    }

    internal static byte[] Frame(ushort command, ushort sequence, byte[] payload) =>
        MiPlayCommandFrameCodec.Encode(command, sequence, payload);
}

// Deterministic stream transport: no device, microphone, player or LAN access.
internal sealed class FusionControlPeer : IAsyncDisposable
{
    private readonly FragmentedDuplexStream stream = new();
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(15));
    private readonly MiPlaySafetyDataSessionCipher cipher;
    internal MiPlayControlConnection Connection { get; }
    internal CancellationToken Token => lifetime.Token;

    internal FusionControlPeer()
    {
        var source = new IPEndPoint(IPAddress.Parse("192.0.2.20"), 50_000);
        var receiver = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 18_899);
        cipher = CreateReceiverCipher(source, receiver);
        Connection = new(stream, source, receiver);
    }

    // Independent spelling of the receiver's documented endpoint key rule.
    internal static MiPlaySafetyDataSessionCipher CreateReceiverCipher(IPEndPoint source, IPEndPoint receiver)
    {
        var endpoints = $"{receiver.Address}{receiver.Port}{source.Address}{source.Port}";
        var mapped = string.Concat(endpoints.Select(c => c is >= '0' and <= '9' ? (char)('a' + c - '0') : c));
        var digest = Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(mapped))).ToLowerInvariant();
        var key = Encoding.ASCII.GetBytes(digest[..16]);
        return new(key, key);
    }

    internal async Task Activate()
    {
        Feed(FusionPlayControlTests.Frame(0x37, 0, "2.1.5071614\0"u8.ToArray()));
        await Connection.ReadAsync(Token);
        Reply(0x1f, 1, FusionInfo());
        Assert.Equal(CanonicalInfo(), Decode(await Connection.ReadAsync(Token)).Payload);
    }

    internal void Feed(byte[] bytes) => Assert.True(stream.Incoming.Writer.TryWrite(bytes));
    internal byte[] Encrypt(byte[] bytes) => cipher.EncryptVersion1(bytes);
    internal void Reply(ushort command, ushort sequence, byte[] payload) =>
        Feed(FusionPlayControlTests.Frame(command, sequence, Encrypt(payload)));
    internal Task<byte[]> NextWireWrite() => stream.Outgoing.Reader.ReadAsync(Token).AsTask();
    internal async Task<MiPlayCommandFrame> NextCommand()
    {
        var frame = Decode(await NextWireWrite());
        Assert.True(frame.Payload.AsSpan().StartsWith(new byte[] { 0, 7, 1, 0xe0 }));
        Assert.True(cipher.TryDecryptVersion1(frame.Payload, out var result));
        return new(frame.Command, frame.Sequence, result!.Plaintext);
    }

    internal static MiPlayCommandFrame Decode(byte[] bytes)
    {
        Assert.True(MiPlayCommandFrameCodec.TryDecode(bytes, out var frame, out var consumed));
        Assert.Equal(bytes.Length, consumed);
        return Assert.IsType<MiPlayCommandFrame>(frame);
    }

    internal static byte[] CanonicalInfo() => MiPlayLegacyDeviceInfoPayloadCodec.Encode(
        new Dictionary<string, string> { ["deviceId"] = "TEST", ["model"] = "Windows PC", ["deviceType"] = "1", ["support"] = "audio" });
    internal static byte[] FusionInfo()
    {
        var bytes = CanonicalInfo(); bytes[0] = 0; bytes[1] = 1; bytes[2] = 0x55;
        return bytes;
    }
    internal static byte[] VolumeNotify(int value)
    {
        var bytes = new byte[] { 6, (byte)'v', (byte)'o', (byte)'l', (byte)'u', (byte)'m', (byte)'e', 7, 0, 0, 0, 0 };
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), value);
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await Connection.DisposeAsync();
        lifetime.Dispose();
    }

    private sealed class FragmentedDuplexStream : Stream
    {
        internal Channel<byte[]> Incoming { get; } = Channel.CreateUnbounded<byte[]>();
        internal Channel<byte[]> Outgoing { get; } = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> remaining;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (remaining.IsEmpty)
            {
                if (!await Incoming.Reader.WaitToReadAsync(cancellationToken)) return 0;
                remaining = await Incoming.Reader.ReadAsync(cancellationToken);
            }
            var count = Math.Min(3, Math.Min(buffer.Length, remaining.Length));
            remaining[..count].CopyTo(buffer); remaining = remaining[count..];
            return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            await Outgoing.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
        }
        protected override void Dispose(bool disposing) { Incoming.Writer.TryComplete(); Outgoing.Writer.TryComplete(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
