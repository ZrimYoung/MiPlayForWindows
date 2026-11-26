using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MiPlay.Platform.Windows;

internal sealed class WindowsVirtualCaptureSource(CaptureSelection.VirtualSystemMix selection) : IAudioCaptureSource
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private IAudioCaptureSource? capture;
    private WindowsDefaultRouteLease? route;
    private MMDevice? monitorDevice;
    private WasapiOut? monitor;
    private LocalMonitorBuffer? monitorBuffer;
    private CancellationTokenRegistration cancellation;
    private CancellationTokenSource? routeWatch;
    private Task? routeWatchTask;
    private bool disposed;

    public CaptureSelection Selection => selection;
    public bool IsRunning => Volatile.Read(ref route) is not null && Volatile.Read(ref capture)?.IsRunning == true;
    public CaptureHealth Health => Volatile.Read(ref capture)?.Health ?? new(DateTimeOffset.UtcNow, null, null, 0);
    public event EventHandler<Exception>? CaptureFailed;

    public async Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (capture is not null) throw new InvalidOperationException("虚拟声卡采集已经启动。");
            using var enumerator = new MMDeviceEnumerator();
            using var virtualDevice = enumerator.GetDevice(selection.EndpointId);
            if (virtualDevice.State != DeviceState.Active || virtualDevice.DataFlow != DataFlow.Render)
                throw new InvalidOperationException("虚拟播放设备不可用，请检查连接后重试。");
            var endpoint = new CaptureSelection.SystemMix(selection.EndpointId, virtualDevice.FriendlyName);
            var source = new RecoveringWindowsCaptureSource(endpoint,
                () => new SystemLoopbackCaptureSource(endpoint, useEventSync: true, onSamples: AppendMonitorAudio));
            try
            {
                capture = source;
                source.CaptureFailed += OnCaptureFailed;
                await source.StartAsync(destination, token).ConfigureAwait(false);
                await WaitForCaptureAsync(source, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                route = WindowsDefaultRouteCoordinator.Shared.Acquire(selection.EndpointId);
                if (!selection.MuteLocalOutput)
                {
                    var monitorId = selection.MonitorEndpointId ?? route.PreviousMultimediaEndpointId;
                    StartMonitor(enumerator, monitorId, destination.Format, source);
                }
                token.ThrowIfCancellationRequested();
                routeWatch = new CancellationTokenSource();
                routeWatchTask = WatchRouteAsync(route, source, routeWatch.Token);
                cancellation = token.Register(() => _ = Task.Run(() => StopSessionAsync(source)));
                token.ThrowIfCancellationRequested();
            }
            catch (Exception error)
            {
                try { await StopCoreAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("虚拟声卡启动失败，恢复 Windows 输出时也遇到了错误。", error, cleanup); }
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    private static async Task WaitForCaptureAsync(IAudioCaptureSource source, CancellationToken token)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!source.IsRunning)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(2))
                throw new InvalidOperationException("虚拟设备的音频采集未能启动。");
            await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    private void StartMonitor(MMDeviceEnumerator enumerator, string? endpointId, PcmFrameFormat format,
        IAudioCaptureSource source)
    {
        if (string.IsNullOrWhiteSpace(endpointId) || StringComparer.OrdinalIgnoreCase.Equals(endpointId, selection.EndpointId))
            throw new InvalidOperationException("请在设置中选择与虚拟声卡不同的本地播放设备，或开启仅音箱播放。");
        monitorDevice = enumerator.GetDevice(endpointId);
        if (monitorDevice.State != DeviceState.Active || monitorDevice.DataFlow != DataFlow.Render)
            throw new InvalidOperationException("本地播放设备不可用，请在设置中重新选择。");
        var buffer = new LocalMonitorBuffer(new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels));
        monitor = new WasapiOut(monitorDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 30);
        monitor.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is { } error) QueueFailure(source, error);
        };
        monitor.Init(buffer);
        Volatile.Write(ref monitorBuffer, buffer);
        monitor.Play();
    }

    private void AppendMonitorAudio(byte[] bytes, int count) => Volatile.Read(ref monitorBuffer)?.Write(bytes, count);

    private async Task WatchRouteAsync(WindowsDefaultRouteLease lease, IAudioCaptureSource source, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (lease.IsCurrent) continue;
                QueueFailure(source, new InvalidOperationException("Windows 的音频输出已更改。请重新开始虚拟声卡投放。"));
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { QueueFailure(source, error); }
    }

    private void OnCaptureFailed(object? sender, Exception error)
    {
        if (sender is IAudioCaptureSource source) QueueFailure(source, error);
    }

    private void QueueFailure(IAudioCaptureSource source, Exception error) =>
        _ = Task.Run(() => StopSessionAsync(source, error));

    private async Task StopSessionAsync(IAudioCaptureSource source, Exception? error = null)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(capture, source)) return;
            try { await StopCoreAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { error = error is null ? cleanup : new AggregateException(error, cleanup); }
        }
        finally { lifecycle.Release(); }
        if (error is not null) CaptureFailed?.Invoke(this, error);
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        cancellation.Dispose();
        cancellation = default;
        routeWatch?.Cancel();
        var source = Interlocked.Exchange(ref capture, null);
        Volatile.Write(ref monitorBuffer, null);
        try
        {
            if (routeWatchTask is not null) await routeWatchTask.ConfigureAwait(false);
            if (source is not null)
            {
                source.CaptureFailed -= OnCaptureFailed;
                await source.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            routeWatch?.Dispose();
            routeWatch = null;
            routeWatchTask = null;
            try { monitor?.Dispose(); }
            finally
            {
                monitor = null;
                try { monitorDevice?.Dispose(); }
                finally
                {
                    monitorDevice = null;
                    Interlocked.Exchange(ref route, null)?.Dispose();
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }
}
