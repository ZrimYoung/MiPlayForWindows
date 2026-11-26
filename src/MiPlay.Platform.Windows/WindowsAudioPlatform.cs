using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace MiPlay.Platform.Windows;

public sealed class WindowsAudioPlatform : IDesktopAudioPlatform
{
    private readonly AudioSourceCatalog catalog = new(activeSessionsOnly: true);
    public bool SupportsLocalMute => true;
    public bool SupportsVirtualAudioRoute => true;
    public event EventHandler? Suspending;
    public WindowsAudioPlatform() => SystemEvents.PowerModeChanged += OnPowerModeChanged;
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Suspending?.Invoke(this, EventArgs.Empty);
    }
    public AudioSourceItem GetDefaultOutputDevice()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return new(device.ID, device.FriendlyName);
    }
    public IReadOnlyList<AudioSourceItem> GetOutputDevices() => catalog.GetOutputDevices();
    public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => catalog.GetCandidateProcesses();
    public IAudioCaptureSource CreateCapture(CaptureSelection selection) => selection switch
    {
        CaptureSelection.SystemMix { MuteLocalOutput: true } system => new WindowsMutedCaptureSource(system),
        CaptureSelection.VirtualSystemMix virtualMix => new WindowsVirtualCaptureSource(virtualMix),
        _ => new RecoveringWindowsCaptureSource(selection, () => catalog.CreateCapture(selection))
    };
    public IMediaPacingClock CreateMediaClock() => MiPlayMediaPacingClock.Create();
    public void Dispose() => SystemEvents.PowerModeChanged -= OnPowerModeChanged;
}
