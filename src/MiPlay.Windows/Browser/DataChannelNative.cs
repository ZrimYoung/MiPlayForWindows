using System.Runtime.InteropServices;

namespace MiPlay.Windows.Browser;

// The ABI is pinned to libdatachannel v0.24.6 shipped by MediaToolkit.WebRtc.Native.win-x64.
internal static class DataChannelNative
{
    private const string Library = "datachannel";

    static DataChannelNative() => NativeLibrary.SetDllImportResolver(typeof(DataChannelNative).Assembly,
        (name, _, _) => name == Library
            ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libDatachannel", "datachannel.dll"))
            : 0);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Configuration
    {
        public nint IceServers;
        public int IceServerCount;
        public nint ProxyServer;
        public nint BindAddress;
        public int CertificateType;
        public int IceTransportPolicy;
        public byte EnableIceTcp;
        public byte EnableIceUdpMux;
        public byte DisableAutoNegotiation;
        public byte ForceMediaTransport;
        public ushort PortRangeBegin;
        public ushort PortRangeEnd;
        public int Mtu;
        public int MaxMessageSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Packetizer
    {
        public uint Ssrc;
        public nint Cname;
        public byte PayloadType;
        public uint ClockRate;
        public ushort SequenceNumber;
        public uint Timestamp;
        public ushort MaxFragmentSize;
        public int NalSeparator;
        public int ObuPacketization;
        public byte PlayoutDelayId;
        public ushort PlayoutDelayMin;
        public ushort PlayoutDelayMax;
        public byte ColorSpaceId;
        public byte ColorChromaSitingHorz;
        public byte ColorChromaSitingVert;
        public byte ColorRange;
        public byte ColorPrimaries;
        public byte ColorTransfer;
        public byte ColorMatrix;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StateChanged(int peer, int state, nint userData);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreatePeerConnection(in Configuration configuration);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeletePeerConnection(int peer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetGatheringStateChangeCallback(int peer, StateChanged callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetStateChangeCallback(int peer, StateChanged callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcAddTrack(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string mediaDescription);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeleteTrack(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetOpusPacketizer(int track, in Packetizer packetizer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainRtcpSrReporter(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetRemoteDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetLocalDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetLocalDescription(int peer, [Out] byte[] buffer, int size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool rtcIsOpen(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetTrackRtpTimestamp(int track, uint timestamp);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSendMessage(int track, byte[] data, int size);

    internal static int Checked(int result, string operation) => result < 0
        ? throw new InvalidOperationException($"WebRTC {operation} ({result})") : result;
}
