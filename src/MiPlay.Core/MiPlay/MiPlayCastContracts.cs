using DLNACast.Core.Models;
using DLNACast.Core.Audio;
using System.Net;
using System.Net.Sockets;

namespace DLNACast.Core.MiPlay;

public enum MiPlayCastState
{
    Idle,
    Connecting,
    Bootstrapping,
    AwaitingReceiver,
    Streaming,
    Stopping,
    Error,
}

public enum MiPlayCastFailureKind
{
    None,
    ReceiverBusy,
    TransportStall,
    CaptureFailed,
}

public sealed record MiPlayCastDiagnostics(
    MiPlayCastState State,
    string Message,
    int BufferedMilliseconds = 0,
    long Overruns = 0,
    long Underruns = 0,
    long AccessUnits = 0,
    long RtpFrames = 0,
    long WireBytes = 0,
    string? LastError = null,
    string? ProtocolEvidence = null,
    double MinimumMediaSendGapMilliseconds = 0,
    double MaximumMediaSendGapMilliseconds = 0,
    long LateMediaSends = 0,
    long CatchUpMediaSends = 0,
    MiPlayCastFailureKind FailureKind = MiPlayCastFailureKind.None,
    long MediaTimelineRebases = 0,
    double MaximumInterReceiverSendSkewMilliseconds = 0,
    int BufferedAccessUnits = 0,
    long AccessUnitBufferStarvations = 0,
    int? ReceiverReportedLatencyMilliseconds = null,
    long? ReceiverReportedRtpPacketCount = null,
    int? ReceiverReportedBitrate = null,
    double MinimumEncodedAccessUnitAgeMilliseconds = 0,
    double MaximumEncodedAccessUnitAgeMilliseconds = 0,
    bool? ReceiverPaused = null,
    bool? ContainsAudiblePcm = null,
    int EncoderPendingInputFrames = 0,
    int EncoderBufferedAccessUnits = 0,
    long PrePlayDiscardedAccessUnits = 0,
    long CaptureDiscontinuities = 0,
    long CaptureRecoverySilenceFrames = 0,
    double? ReceiverReportAgeMilliseconds = null,
    CaptureBufferHealth? CaptureBuffer = null)
{
    public long? MediaTrackGeneration { get; init; }
    public long? MediaTrackObservedAtStopwatchTicks { get; init; }
    public double MaximumCaptureTimestampDeviationMilliseconds { get; init; }
    public double MaximumMediaWriteMilliseconds { get; init; }
    public long? SharedOutputPtsCorrectionCount { get; init; }
    public ulong? SharedOutputPtsCorrectionMicroseconds { get; init; }
    public ulong? SharedOutputTransportAdvance90Khz { get; init; }
}

public sealed record MiPlaySystemAudioRequest(
    RendererDevice Renderer,
    CaptureSelection Selection,
    string FfmpegPath,
    AudioChannelRoute ChannelRoute = AudioChannelRoute.Stereo,
    MiPlayPairSynchronization? PairSynchronization = null,
    MiPlaySharedAudioSession? SharedAudioSession = null,
    int PlaybackDelayMicroseconds = MiPlayProtocolConstants.OtherNetworkPlaybackDelayMicroseconds,
    int AudioBitRate = MiPlayProtocolConstants.AacBitRate)
{
    public void Validate()
    {
        MiPlayAudioQuality.Validate(AudioBitRate);
        ArgumentNullException.ThrowIfNull(Renderer);
        if (Renderer.MiPlayControlPort is <= 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Renderer), "Invalid MiPlay control port.");
        ArgumentNullException.ThrowIfNull(Selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(FfmpegPath);
        if (!Enum.IsDefined(ChannelRoute) && !ChannelRoute.IsTheaterMix())
        {
            throw new ArgumentOutOfRangeException(nameof(ChannelRoute));
        }
        if (ChannelRoute.IsTheater() != (Selection is CaptureSelection.TheaterMix) ||
            ChannelRoute.IsTheater() != (SharedAudioSession?.UsesTheaterAudio == true))
        {
            throw new ArgumentException("A theater route requires a shared theater audio source.", nameof(ChannelRoute));
        }
        if (ChannelRoute.IsTheaterMix() && !SharedAudioSession!.HasTheaterRoute(ChannelRoute))
            throw new ArgumentException("The theater stereo route is not registered in this session.", nameof(ChannelRoute));
        if (SharedAudioSession is not null && PairSynchronization is not null)
        {
            throw new ArgumentException(
                "Shared MiPlay capture already coordinates pair startup.",
                nameof(PairSynchronization));
        }
        if (PlaybackDelayMicroseconds is < MiPlayProtocolConstants.MinimumConfigurablePlaybackDelayMicroseconds or
            > MiPlayProtocolConstants.MaximumConfigurablePlaybackDelayMicroseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(PlaybackDelayMicroseconds));
        }
        if (Renderer.Address.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.Any.Equals(Renderer.Address) ||
            IPAddress.None.Equals(Renderer.Address) ||
            IPAddress.Broadcast.Equals(Renderer.Address) ||
            IPAddress.Loopback.Equals(Renderer.Address))
        {
            throw new ArgumentException(
                "MiPlay requires one explicit, non-loopback IPv4 receiver address.",
                nameof(Renderer));
        }
    }
}

public interface IMiPlaySystemAudioSessionRunner
{
    Task RunAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        CancellationToken cancellationToken);
}

/// <summary>
/// Optional active-session control surface for replacing the capture endpoint
/// without closing the MiPlay control, RTSP, or media connections.
/// </summary>
public interface IMiPlayAudioCaptureController
{
    Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional active-session control surface for inserting the acoustic latency
/// probe without changing the capture source or reconnecting the receiver.
/// </summary>
public interface IMiPlayLatencyProbeController
{
    Task PrepareLatencyProbeAsync(
        CancellationToken cancellationToken = default);

    Task<long> StartLatencyProbeAsync(
        CancellationToken cancellationToken = default);
}

public sealed class MiPlayReceiverVolumeChangedEventArgs(int volume) : EventArgs
{
    public int Volume { get; } = volume is >= 0 and <= 100
        ? volume
        : throw new ArgumentOutOfRangeException(nameof(volume));
}

/// <summary>
/// Optional active-session control surface implemented by MiPlay runners that
/// can serialize receiver-volume commands onto their owned control connection.
/// </summary>
public interface IMiPlayReceiverVolumeController
{
    int? ReceiverVolume { get; }
    event EventHandler<MiPlayReceiverVolumeChangedEventArgs>? ReceiverVolumeChanged;

    Task SetReceiverVolumeAsync(int volume, CancellationToken cancellationToken = default);
}

/// <summary>
/// Active receiver control plane. Open is owned by session startup; these
/// operations serialize Pause, Resume/time-offset recovery, and Close onto the
/// same command connection without interrupting sibling receivers.
/// </summary>
public interface IMiPlayPlaybackController
{
    bool ReceiverPaused { get; }

    Task PauseAsync(CancellationToken cancellationToken = default);
    Task ResumeAsync(CancellationToken cancellationToken = default);
    Task PauseReceiverAsync(CancellationToken cancellationToken = default) =>
        PauseAsync(cancellationToken);
    Task ResumeReceiverAsync(CancellationToken cancellationToken = default) =>
        ResumeAsync(cancellationToken);
    Task CloseAsync(CancellationToken cancellationToken = default);
}

/// <summary>Adjust the active receiver's presentation offset without rebuilding capture or transport.</summary>
public interface IMiPlayPlaybackDelayController
{
    Task SetPlaybackDelayAsync(int microseconds, CancellationToken cancellationToken);
}

/// <summary>A connected receiver closed during initialization, before any audio was opened.</summary>
public sealed class MiPlayBootstrapClosedException(string phase, Exception inner)
    : IOException($"Receiver closed during MiPlay initialization ({phase}).", inner);
