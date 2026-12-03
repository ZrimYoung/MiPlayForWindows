using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

public sealed record DesktopAudioSource(string Mode = "system", string OutputDeviceId = "",
    int? ProcessId = null, bool IncludeChildren = true, string ProcessName = "", long? ProcessStartedAtUtcTicks = null,
    string InputDeviceId = "")
{
    public void Validate()
    {
        if (Mode is not ("system" or "process" or "input") || OutputDeviceId is null || OutputDeviceId.Length > 2048 ||
            InputDeviceId is null || InputDeviceId.Length > 2048 || InputDeviceId.Any(char.IsControl) ||
            Mode == "input" && string.IsNullOrWhiteSpace(InputDeviceId) ||
            Mode == "process" && ProcessId is not > 0 || ProcessName is null || ProcessName.Length > 1024)
            throw new ArgumentException("请选择有效的音频来源。");
    }
    internal CaptureSelection Resolve(IDesktopAudioPlatform platform, bool requireActiveProcess = true)
    {
        Validate();
        if (Mode == "input")
        {
            if (!platform.SupportsInputCapture)
                throw new NotSupportedException("当前平台暂不支持虚拟声卡输入模式。");
            var input = platform.GetInputDevices().FirstOrDefault(d => d.Id == InputDeviceId)
                ?? throw new AudioCaptureException("未检测到所选 BlackHole 虚拟声卡，请确认驱动已安装并重新选择输入设备。");
            return new CaptureSelection.InputDevice(input.Id, input.DisplayName);
        }
        if (Mode == "process")
        {
            if (!requireActiveProcess)
            {
                try
                {
                    using var running = System.Diagnostics.Process.GetProcessById(ProcessId!.Value);
                    if (running.HasExited || ProcessStartedAtUtcTicks is { } birth && running.StartTime.ToUniversalTime().Ticks != birth)
                        throw new AudioCaptureException("所选应用已退出或重新启动，请重新选择音源。");
                }
                catch (AudioCaptureException) { throw; }
                catch (Exception ex) { throw new AudioCaptureException("所选应用已退出，请重新选择音源。", ex); }
                return new CaptureSelection.Process(ProcessId!.Value, string.IsNullOrEmpty(ProcessName) ? "所选应用" : ProcessName, IncludeChildren);
            }
            var app = platform.GetCandidateProcesses().FirstOrDefault(p => p.ProcessId == ProcessId)
                ?? throw new AudioCaptureException("所选应用已退出或没有音频进程，请重新选择音源。");
            return new CaptureSelection.Process(ProcessId!.Value, app.DisplayName, IncludeChildren);
        }
        var device = string.IsNullOrEmpty(OutputDeviceId) ? platform.GetDefaultOutputDevice()
            : platform.GetOutputDevices().FirstOrDefault(d => d.Id == OutputDeviceId)
                ?? throw new AudioCaptureException("所选输出设备已断开，请重新选择音源。");
        return new CaptureSelection.SystemMix(device.Id, device.DisplayName);
    }
}

public sealed record DesktopDiagnostic(int BufferedMilliseconds, long Overruns, long Underruns,
    long AccessUnits, long RtpFrames, long WireBytes, double MaximumMediaSendGapMilliseconds,
    double MaximumInterReceiverSendSkewMilliseconds, int EncoderPendingInputFrames, int EncoderBufferedAccessUnits)
{
    public AudioCaptureDiagnostics? AudioCapture { get; init; }
    public string TransportState { get; init; } = "";
    public bool? ReceiverPaused { get; init; }
    public int? ReceiverReportedLatencyMilliseconds { get; init; }
    public long? ReceiverReportedRtpPacketCount { get; init; }
    public int? ReceiverReportedBitrate { get; init; }
    public double? CastDurationSeconds { get; init; }

    internal static DesktopDiagnostic? From(DLNACast.Core.MiPlay.MiPlayCastDiagnostics? d,
        double? castDurationSeconds = null) => d is null ? null :
        new(d.BufferedMilliseconds, d.Overruns, d.Underruns, d.AccessUnits, d.RtpFrames, d.WireBytes,
            d.MaximumMediaSendGapMilliseconds, d.MaximumInterReceiverSendSkewMilliseconds,
            d.EncoderPendingInputFrames, d.EncoderBufferedAccessUnits)
        {
            AudioCapture = d.AudioCapture,
            TransportState = d.State.ToString(),
            ReceiverPaused = d.ReceiverPaused,
            ReceiverReportedLatencyMilliseconds = d.ReceiverReportedLatencyMilliseconds is >= 0
                ? d.ReceiverReportedLatencyMilliseconds : null,
            ReceiverReportedRtpPacketCount = d.ReceiverReportedRtpPacketCount is >= 0
                ? d.ReceiverReportedRtpPacketCount : null,
            ReceiverReportedBitrate = d.ReceiverReportedBitrate is >= 0 ? d.ReceiverReportedBitrate : null,
            CastDurationSeconds = castDurationSeconds is { } seconds && double.IsFinite(seconds) && seconds >= 0
                ? seconds : null
        };
}
