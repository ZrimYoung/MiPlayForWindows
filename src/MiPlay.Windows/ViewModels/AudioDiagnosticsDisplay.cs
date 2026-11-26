using MiPlay.Desktop.Services;

namespace MiPlay.Windows.ViewModels;

internal static class AudioDiagnosticsDisplay
{
    internal const string NoActivePlayback = "开始投放后，这里会显示每台音箱的采集、发送和接收情况。";

    internal static string Format(DesktopSnapshot snapshot)
    {
        var readings = snapshot.Speakers.Where(speaker => speaker.Selected)
            .Select(speaker => FormatSpeaker(speaker, snapshot.AudioDiagnostics.GetValueOrDefault(speaker.Id))).ToArray();
        return readings.Length == 0 ? NoActivePlayback : string.Join("\n\n", readings);
    }

    private static string FormatSpeaker(SpeakerCard speaker, SpeakerAudioDiagnostics? audio)
    {
        if (audio is null) return $"{speaker.Name}\n{speaker.Message}";

        var queued = audio.BufferedAccessUnits >= 0 ? $"{audio.BufferedAccessUnits} 帧" : "不可用";
        var captureBuffer = audio.CaptureBuffer is { } buffer
            ? $"缓冲 {buffer.BufferedMilliseconds} ms · 欠载 {buffer.Underruns} · 溢出 {buffer.Overruns}"
            : "暂无缓冲数据";
        var receive = (audio.ReceiverLatencyMilliseconds, audio.ReceiverReportAgeMilliseconds) switch
        {
            (int delay, double age) when age <= 5000 => $"接收端回报 {delay} ms",
            (int, double age) => $"接收端回报已过期（{age / 1000:F0} 秒前）",
            _ => "暂无接收端回报"
        };
        var sync = audio.MaximumReceiverSendSkewMilliseconds > 0
            ? $" · 组内发送偏差 {audio.MaximumReceiverSendSkewMilliseconds:F1} ms"
            : "";
        return $"{speaker.Name}\n" +
            $"采集 · {captureBuffer} · 断帧 {audio.CaptureDiscontinuities} · 补静音 {audio.CaptureSilenceFrames} 帧\n" +
            $"发送 · 排队 {queued} · 缓冲欠载 {audio.SendBufferStarvations} · 最大发送间隔 {audio.MaximumSendGapMilliseconds:F1} ms · 最大编码帧排队时间 {audio.MaximumEncodedAgeMilliseconds:F1} ms{sync}\n" +
            receive;
    }
}
