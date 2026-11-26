using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace MiPlay.Platform.Windows;

/// <summary>
/// Captures one render endpoint using the default pre-volume WASAPI loopback,
/// then temporarily mutes that same endpoint. It never reroutes audio or changes its volume level.
/// </summary>
public sealed class WindowsMutedCaptureSource : IAudioCaptureSource
{
    private readonly CaptureSelection.SystemMix selection;
    private readonly IAudioCaptureSource capture;
    private readonly EndpointMuteCoordinator muteCoordinator;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IDisposable? muteLease;
    private CancellationTokenRegistration cancellationRegistration;
    private Exception? failure;
    private bool active, disposed;

    public WindowsMutedCaptureSource(CaptureSelection.SystemMix selection)
        : this(selection, new RecoveringWindowsCaptureSource(selection,
            () => new SystemLoopbackCaptureSource(selection with { MuteLocalOutput = false })), EndpointMuteCoordinator.Shared) { }

    internal WindowsMutedCaptureSource(CaptureSelection.SystemMix selection, IAudioCaptureSource capture, EndpointMuteCoordinator muteCoordinator)
    {
        this.selection = selection;
        this.capture = capture;
        this.muteCoordinator = muteCoordinator;
        capture.CaptureFailed += OnCaptureFailed;
    }

    public CaptureSelection Selection => selection;
    public bool IsRunning => Volatile.Read(ref active) && capture.IsRunning;
    public CaptureHealth Health => capture.Health;
    public event EventHandler<Exception>? CaptureFailed;

    public async Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (active) throw new InvalidOperationException("音频采集已经启动。");
            active = true;
            Interlocked.Exchange(ref failure, null);
            try
            {
                await capture.StartAsync(destination, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref failure) is { } captureFailure) throw captureFailure;
                muteLease = muteCoordinator.Acquire(selection.EndpointId);
                cancellationRegistration = cancellationToken.Register(() => _ = StopAfterCancellationAsync());
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref failure) is { } muteFailure) throw muteFailure;
            }
            catch (Exception exception)
            {
                try { await StopCoreAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("音频采集启动失败，清理时也发生错误。", exception, cleanup); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (!active && muteLease is null) return;
        active = false;
        cancellationRegistration.Dispose();
        cancellationRegistration = default;
        try { await capture.StopAsync().ConfigureAwait(false); }
        finally { Interlocked.Exchange(ref muteLease, null)?.Dispose(); }
    }

    private void OnCaptureFailed(object? sender, Exception exception)
    {
        if (!Volatile.Read(ref active)) return;
        Interlocked.CompareExchange(ref failure, exception, null);
        _ = HandleFailureAsync(exception);
    }

    private async Task HandleFailureAsync(Exception exception)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!active || disposed) return;
            try { await StopCoreAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { exception = new AggregateException(exception, cleanup); }
        }
        finally { gate.Release(); }
        CaptureFailed?.Invoke(this, exception);
    }

    private async Task StopAfterCancellationAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        catch (Exception exception) { CaptureFailed?.Invoke(this, exception); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            capture.CaptureFailed -= OnCaptureFailed;
            try { await StopCoreAsync().ConfigureAwait(false); }
            finally { await capture.DisposeAsync().ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }
}
