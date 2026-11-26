using DLNACast.Core.Abstractions;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DLNACast.Core.Audio;

public sealed class SystemLoopbackCaptureSource : IAudioCaptureSource
{
    private readonly CaptureSelection.SystemMix _selection;
    private readonly bool _useEventSync;
    private readonly Action<byte[], int>? _onSamples;
    private WasapiCapture? _capture;
    private MMDevice? _device;
    private CancellationTokenRegistration _cancellationRegistration;
    private int _stopping;
    private readonly CaptureHealthTracker _health = new();

    public SystemLoopbackCaptureSource(CaptureSelection.SystemMix selection)
        : this(selection, useEventSync: true) { }

    internal SystemLoopbackCaptureSource(CaptureSelection.SystemMix selection, bool useEventSync, Action<byte[], int>? onSamples = null)
    {
        _selection = selection;
        _useEventSync = useEventSync;
        _onSamples = onSamples;
    }

    public CaptureSelection Selection => _selection;
    public bool IsRunning => _capture?.CaptureState == CaptureState.Capturing;
    public CaptureHealth Health => _health.Snapshot();
    public event EventHandler<Exception>? CaptureFailed;

    public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        if (_capture is not null)
        {
            throw new InvalidOperationException("捕获已经启动。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        _health.Reset();
        var assembler = new PcmFrameAssembler(destination);
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(_selection.EndpointId);
            _device = device;
            var capture = new ResponsiveLoopbackCapture(device, _useEventSync)
            {
                WaveFormat = new WaveFormat(
                    destination.Format.SampleRate,
                    destination.Format.BitsPerSample,
                    destination.Format.Channels)
            };
            _capture = capture;
            capture.DataAvailable += (_, args) =>
            {
                if (args.BytesRecorded == 0) return;
                var pcm = args.Buffer.AsSpan(0, args.BytesRecorded);
                _health.Record(pcm);
                assembler.Push(pcm);
                _onSamples?.Invoke(args.Buffer, args.BytesRecorded);
            };
            capture.RecordingStopped += (_, args) =>
            {
                if (args.Exception is not null && Volatile.Read(ref _stopping) == 0)
                    CaptureFailed?.Invoke(this, DescribeFailure(args.Exception));
            };
            capture.StartRecording();
            _cancellationRegistration = cancellationToken.Register(() => _ = StopAsync());
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            try { _ = StopAsync(); }
            catch (Exception cleanup)
            {
                throw DescribeFailure(new AggregateException(failure, cleanup));
            }
            if (failure is OperationCanceledException or UnauthorizedAccessException) throw;
            throw DescribeFailure(failure);
        }
        return Task.CompletedTask;
    }

    private AudioCaptureException DescribeFailure(Exception failure) => new(
        failure.HResult == AudioCaptureException.WindowsDeviceInUseHResult
            ? AudioCaptureException.WindowsDeviceInUseMessage
            : $"无法采集电脑音频输出「{_selection.DisplayName}」。{failure.Message}",
        failure);

    public Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0)
        {
            return Task.CompletedTask;
        }

        try
        {
            _cancellationRegistration.Dispose();
            var capture = Interlocked.Exchange(ref _capture, null);
            var device = Interlocked.Exchange(ref _device, null);
            try { capture?.Dispose(); }
            finally { device?.Dispose(); }
        }
        finally
        {
            Interlocked.Exchange(ref _stopping, 0);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // Windows 11 can signal the shared loopback directly when samples are ready.
    // The receiver's independent playback buffer does not set this cadence.
    private sealed class ResponsiveLoopbackCapture(MMDevice device, bool useEventSync) : WasapiCapture(device, useEventSync, 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            base.GetAudioClientStreamFlags() | AudioClientStreamFlags.Loopback;
    }
}
