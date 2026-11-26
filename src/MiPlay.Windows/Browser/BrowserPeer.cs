using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using static MiPlay.Windows.Browser.DataChannelNative;

namespace MiPlay.Windows.Browser;

internal sealed class BrowserPeer : IAsyncDisposable
{
    private const int Connected = 2;
    private const int Failed = 4;
    private const int GatheringComplete = 2;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StateChanged onGathering;
    private readonly StateChanged onConnection;
    private readonly Channel<AudioPacket> packets;
    private readonly Task sender;
    private readonly int peer;
    private readonly int track;
    private readonly uint initialTimestamp = RandomUInt32();
    private readonly long connectedDeadline = Environment.TickCount64 + 15_000;
    private int state;
    private int dropped;
    private int sent;

    public BrowserPeer(BrowserNetwork network, BrowserAudioOffer offer, IPAddress origin)
    {
        Origin = origin;
        var addr = Marshal.StringToCoTaskMemUTF8(network.Address.ToString());
        try { peer = Checked(rtcCreatePeerConnection(new() { BindAddress = addr, DisableAutoNegotiation = 1 }), "初始化连接"); }
        finally { Marshal.FreeCoTaskMem(addr); }

        onGathering = (_, current, _) => { if (current == GatheringComplete) gathered.TrySetResult(); };
        onConnection = (_, current, _) => Volatile.Write(ref state, current);
        track = -1;
        try
        {
            Checked(rtcSetGatheringStateChangeCallback(peer, onGathering), "注册 ICE 状态监听");
            Checked(rtcSetStateChangeCallback(peer, onConnection), "注册连接状态监听");
            var ssrc = RandomUInt32();
            var payload = offer.PayloadType;
            track = Checked(rtcAddTrack(peer,
                $"m=audio 9 UDP/TLS/RTP/SAVPF {payload}\r\n" +
                $"a=mid:{offer.Mid}\r\na=sendonly\r\na=rtcp-mux\r\n" +
                $"a=rtpmap:{payload} opus/48000/2\r\n" +
                $"a=fmtp:{payload} minptime=10;stereo=1;sprop-stereo=1;useinbandfec=1\r\n" +
                $"a=ssrc:{ssrc} cname:miplay\r\na=ssrc:{ssrc} msid:miplay audio\r\n"), "创建 Opus 轨道");
            var cname = Marshal.StringToCoTaskMemUTF8("miplay");
            try
            {
                Checked(rtcSetOpusPacketizer(track, new()
                {
                    Ssrc = ssrc,
                    Cname = cname,
                    PayloadType = payload,
                    ClockRate = BrowserBroadcast.SampleRate,
                    SequenceNumber = (ushort)RandomUInt32(),
                    Timestamp = initialTimestamp
                }), "配置 Opus RTP");
            }
            finally { Marshal.FreeCoTaskMem(cname); }
            Checked(rtcChainRtcpSrReporter(track), "配置 RTCP");
            Checked(rtcSetRemoteDescription(peer, offer.Sdp, "offer"), "读取浏览器 SDP");
            Checked(rtcSetLocalDescription(peer, "answer"), "生成 SDP 应答");
            packets = Channel.CreateBounded<AudioPacket>(new BoundedChannelOptions(4)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            }, _ => Interlocked.Increment(ref dropped));
            sender = Task.Run(SendAsync);
        }
        catch
        {
            DeleteNativePeer();
            lifetime.Dispose();
            throw;
        }
    }

    public IPAddress Origin { get; }
    public bool IsConnected => Volatile.Read(ref state) == Connected;
    public bool IsExpired => Volatile.Read(ref state) >= Failed ||
        (!IsConnected && Environment.TickCount64 > connectedDeadline);
    public int Dropped => Volatile.Read(ref dropped);
    public int Sent => Volatile.Read(ref sent);

    public async Task<string> GetAnswerAsync(CancellationToken token)
    {
        await gathered.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        var bytes = new byte[4096];
        var count = Checked(rtcGetLocalDescription(peer, bytes, bytes.Length), "读取 SDP 应答");
        return Encoding.UTF8.GetString(bytes, 0, count).TrimEnd('\0');
    }

    public void Enqueue(AudioPacket packet)
    {
        if (IsConnected) packets.Writer.TryWrite(packet);
    }

    private async Task SendAsync()
    {
        try
        {
            await foreach (var packet in packets.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                if (!rtcIsOpen(track)) continue;
                if (rtcSetTrackRtpTimestamp(track, initialTimestamp + packet.Timestamp) >= 0 &&
                    rtcSendMessage(track, packet.Bytes, packet.Bytes.Length) >= 0) Interlocked.Increment(ref sent);
                else Interlocked.Increment(ref dropped);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        packets.Writer.TryComplete();
        try { await sender.ConfigureAwait(false); }
        finally
        {
            DeleteNativePeer();
            lifetime.Dispose();
        }
    }

    private void DeleteNativePeer()
    {
        if (track >= 0) rtcDeleteTrack(track);
        rtcDeletePeerConnection(peer);
        GC.KeepAlive(onGathering);
        GC.KeepAlive(onConnection);
    }

    private static uint RandomUInt32() => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(sizeof(uint)));
}

internal sealed record AudioPacket(byte[] Bytes, uint Timestamp);
