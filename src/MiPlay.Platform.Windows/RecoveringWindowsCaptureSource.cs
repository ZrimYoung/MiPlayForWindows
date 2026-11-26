using System.Runtime.ExceptionServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Platform.Windows;

/// <summary>Reopens an invalidated WASAPI stream while the cast and PCM destination stay active.</summary>
internal sealed class RecoveringWindowsCaptureSource(
    CaptureSelection selection,
    Func<IAudioCaptureSource> createCapture,
    TimeProvider? timeProvider = null,
    IReadOnlyList<TimeSpan>? retryDelays = null) : IAudioCaptureSource
{
    private static readonly TimeSpan[] DefaultDelays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)];
    private static readonly TimeSpan StableStreamLifetime = TimeSpan.FromSeconds(3);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly IReadOnlyList<TimeSpan> delays = retryDelays ?? DefaultDelays;
    private readonly SemaphoreSlim gate = new(1, 1);
    private CaptureRun? active;
    private bool disposed;

    public CaptureSelection Selection => selection;
    public bool IsRunning => Volatile.Read(ref active) is { } run && !run.Token.IsCancellationRequested &&
        (Volatile.Read(ref run.Recovering) || Volatile.Read(ref run.State).Source?.Capture.IsRunning == true);
    public CaptureHealth Health => Volatile.Read(ref active)?.ReadHealth() ?? new(clock.GetUtcNow(), null, null, 0);
    public event EventHandler<Exception>? CaptureFailed;

    public async Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (active is not null) throw new InvalidOperationException("音频采集已经启动。");
            var run = new CaptureRun(destination, cancellationToken, clock.GetUtcNow());
            Volatile.Write(ref active, run);
            try
            {
                await OpenWithRetryAsync(run, failure: null).ConfigureAwait(false);
            }
            catch
            {
                Volatile.Write(ref active, null);
                run.Lifetime.Dispose();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task OpenWithRetryAsync(CaptureRun run, Exception? failure)
    {
        while (true)
        {
            run.Token.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                if (AudioCaptureException.HasWindowsError(failure, AudioCaptureException.WindowsDeviceInvalidatedHResult))
                    run.Invalidated = true;
                else if (!run.Invalidated || !AudioCaptureException.HasWindowsError(failure, AudioCaptureException.WindowsDeviceInUseHResult))
                    ExceptionDispatchInfo.Throw(failure);

                if (run.Attempts == delays.Count)
                    throw new AudioCaptureException("Windows 音频输出变化后，采集未能恢复。请重新开始投放。", failure);
                await Task.Delay(delays[run.Attempts++], clock, run.Token).ConfigureAwait(false);
            }

            var source = new SourceState(createCapture());
            source.Handler = (_, error) =>
            {
                if (Interlocked.CompareExchange(ref source.Failure, error, null) is null)
                    _ = Task.Run(() => HandleFailureAsync(run, source, error));
            };
            source.Capture.CaptureFailed += source.Handler;
            Volatile.Write(ref run.State, run.State with { Source = source });
            try
            {
                await source.Capture.StartAsync(run.Destination, run.Token).ConfigureAwait(false);
                run.Token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref source.Failure) is { } immediateFailure)
                    ExceptionDispatchInfo.Throw(immediateFailure);
                source.OpenedAt = clock.GetTimestamp();
                return;
            }
            catch (Exception error)
            {
                try { await ReleaseSourceAsync(run, source).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                failure = error;
            }
        }
    }

    private async Task HandleFailureAsync(CaptureRun run, SourceState source, Exception failure)
    {
        Exception? terminal = null;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(active, run) || !ReferenceEquals(run.State.Source, source) ||
                run.Token.IsCancellationRequested) return;

            if (clock.GetElapsedTime(source.OpenedAt) >= StableStreamLifetime)
            {
                run.Attempts = 0;
                run.Invalidated = false;
            }
            Volatile.Write(ref run.Recovering, true);
            try
            {
                await ReleaseSourceAsync(run, source).ConfigureAwait(false);
                await OpenWithRetryAsync(run, failure).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { }
            catch (Exception error) { terminal = error; }
            finally { Volatile.Write(ref run.Recovering, false); }
        }
        finally { gate.Release(); }

        if (terminal is not null && ReferenceEquals(Volatile.Read(ref active), run) && !run.Token.IsCancellationRequested)
            CaptureFailed?.Invoke(this, terminal);
    }

    private static async Task ReleaseSourceAsync(CaptureRun run, SourceState source)
    {
        source.Capture.CaptureFailed -= source.Handler;
        Volatile.Write(ref run.State, new CaptureState(run.ReadHealth(), null));
        try { await source.Capture.StopAsync().ConfigureAwait(false); }
        finally { await source.Capture.DisposeAsync().ConfigureAwait(false); }
    }

    public Task StopAsync() => CloseAsync(dispose: false);
    public ValueTask DisposeAsync() => new(CloseAsync(dispose: true));

    private async Task CloseAsync(bool dispose)
    {
        var run = Volatile.Read(ref active);
        // Cancel a delay or activation before waiting for the lifecycle gate.
        try
        {
            if (run is not null)
            {
                try { await run.Lifetime.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
        }
        finally { await CloseRunAsync(run, dispose).ConfigureAwait(false); }
    }

    private async Task CloseRunAsync(CaptureRun? run, bool dispose)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (dispose) disposed = true;
            if (active is not { } current || (!dispose && run is not null && !ReferenceEquals(run, current))) return;
            Volatile.Write(ref active, null);
            try
            {
                if (current.State.Source is { } source) await ReleaseSourceAsync(current, source).ConfigureAwait(false);
            }
            finally { current.Lifetime.Dispose(); }
        }
        finally { gate.Release(); }
    }

    private sealed class CaptureRun
    {
        internal CaptureRun(PcmFrameBuffer destination, CancellationToken token, DateTimeOffset startedAt)
        {
            Destination = destination;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Token = Lifetime.Token;
            State = new(new CaptureHealth(startedAt, null, null, 0), null);
        }

        internal PcmFrameBuffer Destination { get; }
        internal CancellationTokenSource Lifetime { get; }
        internal CancellationToken Token { get; }
        internal CaptureState State;
        internal bool Recovering, Invalidated;
        internal int Attempts;

        internal CaptureHealth ReadHealth()
        {
            var state = Volatile.Read(ref State);
            var live = state.Source?.Capture.Health;
            return live is null ? state.Completed : state.Completed with
            {
                LastPacketAt = live.LastPacketAt ?? state.Completed.LastPacketAt,
                LastAudiblePacketAt = live.LastAudiblePacketAt ?? state.Completed.LastAudiblePacketAt,
                PacketCount = state.Completed.PacketCount + live.PacketCount,
                Buffer = live.Buffer
            };
        }
    }

    private sealed record CaptureState(CaptureHealth Completed, SourceState? Source);

    private sealed class SourceState(IAudioCaptureSource capture)
    {
        internal IAudioCaptureSource Capture { get; } = capture;
        internal long OpenedAt { get; set; }
        internal EventHandler<Exception>? Handler;
        internal Exception? Failure;
    }
}
