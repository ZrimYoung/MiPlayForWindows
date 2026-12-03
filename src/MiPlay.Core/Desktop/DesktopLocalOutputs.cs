using DLNACast.Core.Abstractions;
using DLNACast.Core.Models;

namespace MiPlay.Desktop.Services;

public sealed partial class DesktopController
{
    private readonly SemaphoreSlim localOutputGate = new(1, 1);
    private readonly HashSet<string> localSelected = new(StringComparer.Ordinal);
    private IAudioCaptureSource? localCapture;
    private bool localPaused;

    public async Task SetLocalSelectedAsync(string deviceId, bool selected)
    {
        if (localPlayback is null) throw new NotSupportedException("此平台未启用本机输出。");
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            await localOutputGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (!selected)
                {
                    lock (sync)
                    {
                        if (!localSelected.Remove(deviceId)) return;
                        ConfigureLocalOutputsLocked();
                        if (localSelected.Count > 0) return;
                    }
                    await ReleaseLocalCaptureAsync().ConfigureAwait(false);
                    return;
                }

                DesktopAudioSource source;
                bool temporarilyMute;
                lock (sync)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (localSelected.Contains(deviceId)) return;
                    if (localSelected.Count >= 4) throw new InvalidOperationException("最多可同时选择 4 个本机输出。");
                    if (modeChanging || playbackControlBusy || localPaused ||
                        GetPlaybackTargetsLocked().Any(e => e.Service.ReceiverPaused))
                        throw new InvalidOperationException("请继续播放或等切换完成后再加入本机设备。");
                    source = settings.AudioSource ?? new();
                    if (!settings.SynchronizedPlayback || source.Mode == "system")
                        throw new InvalidOperationException("请启用同步投放，并选择指定应用或 BlackHole 输入。");
                    temporarilyMute = source.Mode == "process" && !settings.MuteLocalOutput;
                }
                var current = platform.GetOutputDevices();
                if (!current.Any(device => device.Id == deviceId && IsPhysicalOutput(device)))
                    throw new ArgumentException("请选择在线的真实音频输出设备。");
                if (localCapture is null)
                {
                    var selection = source.Resolve(platform, requireActiveProcess: false);
                    try
                    {
                        if (temporarilyMute) await platform.SetMutedAsync(true, lifetime.Token).ConfigureAwait(false);
                        localCapture = await platform.AcquireLocalCaptureAsync(selection, OnLocalCaptureFailed, lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        if (temporarilyMute) await platform.SetMutedAsync(false).ConfigureAwait(false);
                        throw;
                    }
                }
                lock (sync)
                {
                    outputDevices = current;
                    localSelected.Add(deviceId);
                    ConfigureLocalOutputsLocked();
                }
            }
            finally { localOutputGate.Release(); }
        }
        finally { configurationGate.Release(); Publish(); }
    }

    public void SetLocalOutputLevel(string deviceId, int? volume = null, int? delay = null, int? standaloneDelay = null)
    {
        if (localPlayback is null) throw new NotSupportedException("此平台未启用本机输出。");
        lock (sync)
        {
            if (!outputDevices.Any(device => device.Id == deviceId && IsPhysicalOutput(device)))
                throw new ArgumentException("请选择在线的真实音频输出设备。");
            var previous = GetLocalOutputLocked(deviceId);
            var updated = previous with
            {
                Volume = volume ?? previous.Volume, DelayMilliseconds = delay ?? previous.DelayMilliseconds,
                StandaloneDelayMilliseconds = standaloneDelay ?? previous.StandaloneDelayMilliseconds,
            };
            settings = settings with { LocalOutputs = NormalizeLocalOutputs(
                [updated, .. (settings.LocalOutputs ?? []).Where(device => device.DeviceId != deviceId)]) };
            SaveSettings();
            ConfigureLocalOutputsLocked();
        }
        Publish();
    }

    public void SetLocalOutputs(DesktopLocalOutput[] devices)
    {
        if (localPlayback is null) throw new NotSupportedException("此平台未启用本机输出。");
        var normalized = NormalizeLocalOutputs(devices);
        lock (sync)
        {
            if (normalized.Length != devices.Length || normalized.Any(saved =>
                !outputDevices.Any(device => device.Id == saved.DeviceId && IsPhysicalOutput(device))))
                throw new ArgumentException("请选择在线的真实音频输出设备。");
            settings = settings with { LocalOutputs = normalized };
            SaveSettings();
            ConfigureLocalOutputsLocked();
        }
        Publish();
    }

    private DesktopLocalOutput GetLocalOutputLocked(string id) =>
        settings.LocalOutputs?.FirstOrDefault(output => output.DeviceId == id) ?? new(id);

    private void ConfigureLocalOutputsLocked() =>
        localPlayback?.Configure(localSelected.Select(GetLocalOutputLocked).ToArray());

    internal static bool IsPhysicalOutput(AudioSourceItem device) => device.PhysicalOutput && !device.VirtualDevice;

    private static DesktopLocalOutput[] NormalizeLocalOutputs(DesktopLocalOutput[] devices) =>
        devices.Where(device => device?.DeviceId is { Length: > 0 and <= 1024 })
            .DistinctBy(device => device.DeviceId).Take(128)
            .Select(device => device with { Volume = Math.Clamp(device.Volume, 0, 100),
                DelayMilliseconds = Math.Clamp(device.DelayMilliseconds, -500, 500),
                StandaloneDelayMilliseconds = Math.Clamp(device.StandaloneDelayMilliseconds, 30, 2000) }).ToArray();

    private async Task UpdateOutputDevicesAsync(IReadOnlyList<AudioSourceItem> devices)
    {
        await localOutputGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            bool stop;
            lock (sync)
            {
                outputDevices = devices;
                var physical = devices.Where(IsPhysicalOutput).Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
                if (localSelected.RemoveWhere(id => !physical.Contains(id)) == 0) return;
                ConfigureLocalOutputsLocked();
                stop = localSelected.Count == 0;
            }
            if (stop) await ReleaseLocalCaptureAsync().ConfigureAwait(false);
        }
        finally { localOutputGate.Release(); }
    }

    private async Task StopLocalOutputsAsync(object? failedCapture = null)
    {
        if (localPlayback is null) return;
        await localOutputGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (failedCapture is not null && !ReferenceEquals(failedCapture, localCapture)) return;
            lock (sync)
            {
                localSelected.Clear();
                ConfigureLocalOutputsLocked();
            }
            await ReleaseLocalCaptureAsync().ConfigureAwait(false);
        }
        finally { localOutputGate.Release(); Publish(); }
    }

    private async Task ReleaseLocalCaptureAsync()
    {
        var capture = localCapture;
        localCapture = null;
        bool restoreDirect;
        lock (sync)
        {
            restoreDirect = settings.AudioSource?.Mode == "process" && !settings.MuteLocalOutput;
            localPaused = false;
            localPlayback?.SetPaused(false);
            localPlayback?.EndCapture();
        }
        if (capture is null) return;
        capture.CaptureFailed -= OnLocalCaptureFailed;
        try { await capture.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (restoreDirect) await platform.SetMutedAsync(false).ConfigureAwait(false);
        }
    }

    private void OnLocalCaptureFailed(object? sender, Exception failure)
    {
        _ = Task.Run(async () =>
        {
            store.Log("local-capture", failure.Message);
            try { await StopLocalOutputsAsync(sender).ConfigureAwait(false); }
            catch (Exception ex) { store.Log("local-capture-close", ex.Message); }
        });
    }
}
