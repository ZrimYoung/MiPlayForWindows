using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

public sealed record DesktopLocalOutput(string DeviceId, int Volume = 70, int DelayMilliseconds = 0,
    int StandaloneDelayMilliseconds = 100);

public interface IDesktopLocalPlayback
{
    void Configure(IReadOnlyList<DesktopLocalOutput> devices);
    void Write(PcmFrameRead frame, CaptureSelection selection);
    void UpdateReference(ulong sourceMicroseconds, ulong presentationMicroseconds);
    void EndCapture();
    void FollowNetworkClock(bool follow) { }
    void SetPaused(bool paused) { }
    IReadOnlyList<string> ActiveDeviceIds => [];
    bool FollowingNetworkClock => false;
    string Status { get; }
}

internal static class DesktopLocalPlaybackSource
{
    internal static bool HasIsolatedCapture(CaptureSelection selection) =>
        selection is CaptureSelection.InputDevice or CaptureSelection.Process;

    internal static bool CanRender(CaptureSelection selection) =>
        selection is CaptureSelection.InputDevice or CaptureSelection.Process { MuteLocalOutput: true };
}
