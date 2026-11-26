using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Models;

namespace DLNACast.Core.Audio;

public sealed class ProcessLoopbackCaptureSource(CaptureSelection.Process selection) : IAudioCaptureSource
{
    private const int IdleCheckMilliseconds = 1000;
    private const uint AudioBufferFlagSilent = 0x2;
    private readonly CaptureSelection.Process _selection = selection;
    private readonly CaptureHealthTracker _health = new();
    private readonly object _stateLock = new();
    private CaptureRun? _run;
    private bool _disposed;

    public CaptureSelection Selection => _selection;
    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _run is { Started.Task.IsCompletedSuccessfully: true, Finished.Task.IsCompleted: false };
        }
    }
    public CaptureHealth Health => _health.Snapshot();
    public event EventHandler<Exception>? CaptureFailed;

    public async Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (Environment.OSVersion.Version.Build < 20_348)
        {
            throw new PlatformNotSupportedException("单进程音频捕获需要 Windows 11。");
        }

        CaptureRun run;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not null) throw new InvalidOperationException("捕获已经启动。");

            run = new CaptureRun(cancellationToken);
            _run = run;
            _health.Reset();
            try
            {
                var thread = new Thread(() => RunCapture(run, destination))
                {
                    IsBackground = true,
                    Name = "MiPlay process-loopback capture"
                };
                thread.SetApartmentState(ApartmentState.MTA);
                thread.Start();
            }
            catch
            {
                _run = null;
                run.Lifetime.Dispose();
                throw;
            }
        }

        _ = NotifyCaptureFailureAsync(run);
        try { await run.Started.Task.ConfigureAwait(false); }
        catch
        {
            await StopRunAsync(run).ConfigureAwait(false);
            throw;
        }
    }

    private void RunCapture(CaptureRun run, PcmFrameBuffer destination)
    {
        Exception? failure = null;
        try
        {
            run.Token.ThrowIfCancellationRequested();
            ProcessLoopbackInterop.InitializeMta();
            try { Capture(run, destination); }
            finally { ProcessLoopbackInterop.UninitializeMta(); }
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            if (failure is not null) run.Started.TrySetException(failure);
            else run.Started.TrySetCanceled(run.Token);
            run.Finished.TrySetResult(failure);
        }
    }

    private void Capture(CaptureRun run, PcmFrameBuffer destination)
    {
        using var process = GetSelectedProcess();
        ValidateProcessIdentity(process);
        using var sampleReady = new AutoResetEvent(false);
        var audioClient = ProcessLoopbackInterop.ActivateOnMtaThread(
            _selection.ProcessId, _selection.IncludeChildren, run.Token);
        IAudioCaptureClientNative? captureClient = null;
        var started = false;
        try
        {
            run.Token.ThrowIfCancellationRequested();
            ValidateProcessIdentity(process);
            InitializeClient(audioClient, sampleReady, destination.Format.SampleRate);

            var captureClientGuid = typeof(IAudioCaptureClientNative).GUID;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref captureClientGuid, out var captureService));
            captureClient = (IAudioCaptureClientNative)captureService;
            run.Token.ThrowIfCancellationRequested();
            Marshal.ThrowExceptionForHR(audioClient.Start());
            started = true;
            run.Started.TrySetResult();

            CapturePackets(captureClient, process, sampleReady, new PcmFrameAssembler(destination), run.Token);
        }
        finally
        {
            try { if (started) audioClient.Stop(); }
            finally
            {
                // WASAPI requires the capture client to be released on the
                // same thread that acquired it through GetService.
                try { if (captureClient is not null) Marshal.FinalReleaseComObject(captureClient); }
                finally { Marshal.FinalReleaseComObject(audioClient); }
            }
        }
    }

    private static void InitializeClient(IAudioClientNative audioClient, AutoResetEvent sampleReady, int sampleRate)
    {
        var format = WaveFormatEx.CreateFloatStereo(sampleRate);
        var formatPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(format, formatPointer, false);
            // Shared event-driven streams use the engine's buffer and scheduling period.
            Marshal.ThrowExceptionForHR(audioClient.Initialize(
                0,
                ProcessLoopbackInterop.AudioClientStreamFlagsLoopback |
                ProcessLoopbackInterop.AudioClientStreamFlagsEventCallback,
                0, 0, formatPointer, IntPtr.Zero));
        }
        finally { Marshal.FreeCoTaskMem(formatPointer); }
        Marshal.ThrowExceptionForHR(audioClient.SetEventHandle(sampleReady.SafeWaitHandle.DangerousGetHandle()));
    }

    private void CapturePackets(IAudioCaptureClientNative captureClient, Process process, AutoResetEvent sampleReady,
        PcmFrameAssembler assembler, CancellationToken cancellationToken)
    {
        // Cancellation wins when both handles are signalled. A quiet process
        // may never signal sampleReady, so a slow backstop checks liveness.
        WaitHandle[] handles = [cancellationToken.WaitHandle, sampleReady];
        using var scratch = new PcmPacketScratch();
        while (WaitHandle.WaitAny(handles, IdleCheckMilliseconds) != 0)
        {
            if (process.HasExited) throw ProcessExited();
            while (!cancellationToken.IsCancellationRequested)
            {
                Marshal.ThrowExceptionForHR(captureClient.GetNextPacketSize(out var packetFrames));
                if (packetFrames == 0) break;
                Marshal.ThrowExceptionForHR(captureClient.GetBuffer(
                    out var data, out var frameCount, out var flags, out _, out _));
                try
                {
                    var pcm = scratch.Convert(data, frameCount, (flags & AudioBufferFlagSilent) != 0);
                    _health.Record(pcm);
                    assembler.Push(pcm);
                }
                finally { Marshal.ThrowExceptionForHR(captureClient.ReleaseBuffer(frameCount)); }
            }
        }
    }

    private async Task NotifyCaptureFailureAsync(CaptureRun run)
    {
        // Notify only after native cleanup. A listener may stop/dispose this source.
        var failure = await run.Finished.Task.ConfigureAwait(false);
        if (failure is not null && run.Started.Task.IsCompletedSuccessfully && !run.Token.IsCancellationRequested)
            CaptureFailed?.Invoke(this, failure);
    }

    private Process GetSelectedProcess()
    {
        try { return Process.GetProcessById(_selection.ProcessId); }
        catch (ArgumentException e) { throw ProcessExited(e); }
    }

    private void ValidateProcessIdentity(Process process)
    {
        if (process.HasExited || (_selection.StartedAt is { } startedAt && process.StartTime.ToUniversalTime() != startedAt))
            throw ProcessExited();
    }

    private InvalidOperationException ProcessExited(Exception? cause = null) =>
        new($"音频应用 {_selection.DisplayName} 已退出，请重新选择音频来源。", cause);

    internal sealed class PcmPacketScratch : IDisposable
    {
        private float[]? _samples;
        private byte[]? _pcm;

        internal ReadOnlySpan<byte> Convert(IntPtr data, uint frameCount, bool silent)
        {
            var sampleCount = checked((int)frameCount * PcmFrameBuffer.Channels);
            var pcm = EnsureCapacity(ref _pcm, checked(sampleCount * sizeof(short)));
            if (silent || data == IntPtr.Zero)
            {
                pcm.Clear();
                return pcm;
            }

            var samples = EnsureCapacity(ref _samples, sampleCount);
            Marshal.Copy(data, _samples!, 0, sampleCount);
            Span<short> output = MemoryMarshal.Cast<byte, short>(pcm);
            for (var i = 0; i < samples.Length; i++)
            {
                var clamped = Math.Clamp(samples[i], -1f, 1f);
                output[i] = (short)Math.Round(clamped * short.MaxValue);
            }
            return pcm;
        }

        private static Span<T> EnsureCapacity<T>(ref T[]? buffer, int count)
        {
            if (buffer is null || buffer.Length < count)
            {
                var replacement = ArrayPool<T>.Shared.Rent(count);
                if (buffer is not null) ArrayPool<T>.Shared.Return(buffer, clearArray: true);
                buffer = replacement;
            }
            return buffer.AsSpan(0, count);
        }

        public void Dispose()
        {
            if (_samples is not null) ArrayPool<float>.Shared.Return(_samples, clearArray: true);
            if (_pcm is not null) ArrayPool<byte>.Shared.Return(_pcm, clearArray: true);
            _samples = null;
            _pcm = null;
        }
    }

    public Task StopAsync()
    {
        CaptureRun? run;
        lock (_stateLock) run = _run;
        return run is null ? Task.CompletedTask : StopRunAsync(run);
    }

    private async Task StopRunAsync(CaptureRun run)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_run, run)) return;
            run.Lifetime.Cancel();
        }
        await run.Finished.Task.ConfigureAwait(false);
        lock (_stateLock)
        {
            if (!ReferenceEquals(_run, run)) return;
            _run = null;
            run.Lifetime.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock) _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private sealed class CaptureRun
    {
        internal CaptureRun(CancellationToken cancellationToken)
        {
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = Lifetime.Token;
        }

        internal CancellationTokenSource Lifetime { get; }
        internal CancellationToken Token { get; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Exception?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSecond;
    public uint AverageBytesPerSecond;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort ExtraSize;

    public static WaveFormatEx CreateFloatStereo(int sampleRate = PcmFrameBuffer.SampleRate) => new()
    {
        FormatTag = 3,
        Channels = PcmFrameBuffer.Channels,
        SamplesPerSecond = checked((uint)sampleRate),
        AverageBytesPerSecond = checked((uint)(sampleRate * PcmFrameBuffer.Channels * sizeof(float))),
        BlockAlign = PcmFrameBuffer.Channels * sizeof(float),
        BitsPerSample = sizeof(float) * 8,
        ExtraSize = 0
    };
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClientNative
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint bufferFrames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint paddingFrames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClientNative
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
