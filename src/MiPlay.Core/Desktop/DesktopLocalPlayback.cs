using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

public sealed record DesktopLocalOutput(string DeviceId, int Volume = 70, int DelayMilliseconds = 0);

public interface IDesktopLocalPlayback
{
    void Configure(IReadOnlyList<DesktopLocalOutput> devices);
    void Write(PcmFrameRead frame, CaptureSelection selection);
    void UpdateReference(ulong sourceMicroseconds, ulong presentationMicroseconds);
    void EndCapture();
    string Status { get; }
}
