using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

public sealed record SpeakerAudioDiagnostics(
    CaptureBufferHealth? CaptureBuffer, long CaptureDiscontinuities, long CaptureSilenceFrames,
    int BufferedAccessUnits, long SendBufferStarvations, double MaximumSendGapMilliseconds,
    double MaximumEncodedAgeMilliseconds, double MaximumReceiverSendSkewMilliseconds,
    int? ReceiverLatencyMilliseconds, double? ReceiverReportAgeMilliseconds)
{
    internal static SpeakerAudioDiagnostics? From(MiPlayCastDiagnostics? reading) =>
        reading is null || reading.AccessUnits == 0
            ? null
            : new(
                reading.CaptureBuffer, reading.CaptureDiscontinuities, reading.CaptureRecoverySilenceFrames,
                reading.BufferedAccessUnits, reading.AccessUnitBufferStarvations,
                reading.MaximumMediaSendGapMilliseconds, reading.MaximumEncodedAccessUnitAgeMilliseconds,
                reading.MaximumInterReceiverSendSkewMilliseconds,
                reading.ReceiverReportedLatencyMilliseconds, reading.ReceiverReportAgeMilliseconds);
}
