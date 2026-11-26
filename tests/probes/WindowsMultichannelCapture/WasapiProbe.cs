using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowsMultichannelCapture;

internal sealed record EndpointDescription(string Id, string Name, string DataFlow, PcmFormat? MixFormat, string? FormatError);
internal sealed record ProbeError(string Stage, string HResult, string Message);

internal sealed class ProbeReport(ProbeOptions options)
{
    public string Mode { get; } = options.Mode;
    public string Verdict { get; set; } = "failed";
    public string? Reason { get; set; }
    public string? WavPath { get; set; }
    public bool MetricsOnly => options.WavPath is null;
    public EndpointDescription? RenderEndpoint { get; set; }
    public EndpointDescription? CaptureEndpoint { get; set; }
    public string RequestedRenderShareMode => options.Mode == "synthetic" ? "exclusive" : "unknown";
    public string RequestedCaptureShareMode => options.ExclusiveCapture ? "exclusive" : "shared";
    public string RenderShareMode => RenderStarted ? "exclusive" : "unknown";
    public string? CaptureShareMode => CaptureStarted ? RequestedCaptureShareMode : null;
    public string? SyntheticLayout => options.Mode == "synthetic" ? options.Layout?.Name : null;
    public PcmFormat? RequestedRenderFormat { get; set; }
    public PcmFormat? RequestedCaptureFormat { get; set; }
    public PcmFormat? RenderStreamFormat { get; set; }
    public PcmFormat? CaptureStreamFormat { get; set; }
    public bool CaptureStarted { get; set; }
    public bool RenderStarted { get; set; }
    public bool StreamsOverlapped { get; set; }
    public int SyntheticFramesSubmitted { get; set; }
    public int RecordedFrames { get; set; }
    public int RenderEvents { get; set; }
    public int CaptureEvents { get; set; }
    public int CapturePackets { get; set; }
    public int SilentFrames { get; set; }
    public int DiscontinuityPackets { get; set; }
    public int TimestampErrorPackets { get; set; }
    public int CaptureFramesDroppedByProbe { get; set; }
    public long? FirstCaptureDevicePosition { get; set; }
    public long? LastCaptureDevicePosition { get; set; }
    public long? FirstCaptureQpc100ns { get; set; }
    public long? LastCaptureQpc100ns { get; set; }
    public double? CaptureElapsedMilliseconds { get; set; }
    public ChannelMeasurement[] Channels { get; set; } = [];
    public ProbeError? Error { get; set; }

    internal void Fail(string stage, Exception error)
    {
        Verdict = "failed";
        Error ??= new(stage, $"0x{error.HResult:X8}", error.Message);
    }
}

internal static class WasapiProbe
{
    private const int BufferSizeNotAligned = unchecked((int)0x88890019);
    private static readonly TimeSpan RecordingTail = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumRenderWait = TimeSpan.FromSeconds(3);

    internal static EndpointDescription[] ListEndpoints()
    {
        using var enumerator = new MMDeviceEnumerator();
        var endpoints = new List<EndpointDescription>();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                using (device) endpoints.Add(Describe(device, includeMixFormat: true));
        return endpoints.ToArray();
    }

    internal static PcmRecording? Run(ProbeOptions options, ProbeReport report, CancellationToken cancellation)
    {
        string stage = "prepare";
        ProbeSignal? signal = null;
        PcmRecording? recording = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (options.RenderId is not null && options.Layout is { } renderLayout)
            {
                signal = PcmProbeSignal.Create(renderLayout, options.SampleRate, options.Bits, options.Seconds);
                report.RequestedRenderFormat = signal.Format;
            }
            var requestedCaptureFormat = options.ExclusiveCapture
                ? signal?.WaveFormat ?? PcmProbeSignal.CreateWaveFormat(options.Layout!, options.SampleRate, options.Bits)
                : null;
            if (requestedCaptureFormat is not null) report.RequestedCaptureFormat = PcmFormat.Describe(requestedCaptureFormat);

            using var enumerator = new MMDeviceEnumerator();
            using var captureReady = new AutoResetEvent(false);
            using var renderReady = new AutoResetEvent(false);
            stage = "get-paired-recording-endpoint";
            using var captureDevice = GetDevice(enumerator, options.CaptureId, DataFlow.Capture);
            report.CaptureEndpoint = Describe(captureDevice);
            stage = "configure-recording-stream";
            using var captureClient = requestedCaptureFormat is not null
                ? OpenExclusive(captureDevice, requestedCaptureFormat, captureReady)
                : OpenSharedCapture(captureDevice, captureReady);
            var captureFormat = requestedCaptureFormat ?? captureClient.MixFormat;
            report.CaptureStreamFormat = PcmFormat.Describe(captureFormat);
            recording = new(captureFormat, report.CaptureStreamFormat, options.Seconds + 4);

            stage = "get-playback-endpoint";
            using var renderDevice = options.RenderId is null ? null : GetDevice(enumerator, options.RenderId, DataFlow.Render);
            if (renderDevice is not null) report.RenderEndpoint = Describe(renderDevice);
            stage = "configure-exclusive-playback";
            using var renderClient = renderDevice is null ? null : OpenExclusive(renderDevice, signal!.WaveFormat, renderReady);
            var renderer = renderClient is null ? null : new ExclusiveSignalWriter(renderClient, signal!);
            if (renderer is not null) report.RenderStreamFormat = signal!.Format;

            var captureService = captureClient.AudioCaptureClient;
            try
            {
                stage = "start-recording";
                captureClient.Start();
                report.CaptureStarted = true;
                if (renderer is not null)
                {
                    stage = "start-exclusive-playback";
                    renderer.WriteNextBuffer();
                    renderClient!.Start();
                    report.RenderStarted = true;
                }

                stage = "stream";
                Pump(options, captureService, recording, captureReady, renderer, renderReady, report, cancellation);
            }
            finally
            {
                if (report.RenderStarted) TryStop(renderClient!, "stop-playback", report);
                if (report.CaptureStarted) TryStop(captureClient, "stop-recording", report);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (report.Error is null) report.Verdict = "cancelled";
        }
        catch (Exception ex) { report.Fail(stage, ex); }

        if (recording is not null)
        {
            report.RecordedFrames = recording.ByteCount / recording.Format.BlockAlign;
            var recordedPcm = recording.Buffer.AsSpan(0, recording.ByteCount);
            try { report.Channels = PcmProbeSignal.Evaluate(recordedPcm, recording.Format, signal); }
            finally
            {
                if (options.WavPath is null) recordedPcm.Clear();
            }
        }
        if (report.Error is null && report.Verdict != "cancelled") SetVerdict(signal, report);
        return options.WavPath is null ? null : recording;
    }

    private static void SetVerdict(ProbeSignal? signal, ProbeReport report)
    {
        if (report.RecordedFrames == 0)
        {
            report.Reason = "No PCM frames were received.";
            return;
        }
        if (report.CaptureFramesDroppedByProbe > 0)
        {
            report.Reason = "The probe reached its recording capacity.";
            return;
        }
        if (signal is null)
        {
            report.Verdict = "recorded";
            report.Reason = "Only the recording endpoint was observed. The external player, playback format and playback share mode remain unverified.";
            return;
        }

        var actual = report.CaptureStreamFormat!;
        if (!report.StreamsOverlapped)
            report.Reason = "No capture packet arrived while exclusive playback was active.";
        else if (actual.Channels != signal.Format.Channels || actual.EffectiveMask != signal.Format.EffectiveMask)
            report.Reason = "The recording endpoint did not expose the requested independent channel layout.";
        else if (report.Channels.Any(channel => channel.MarkerMatched != true))
            report.Reason = "Missing, swapped, clipped or cross-fed channel markers.";
        else
        {
            report.Verdict = "passed";
            report.Reason = "Exclusive playback and paired recording overlapped; all expected channel markers were isolated.";
        }
    }

    private static void Pump(ProbeOptions options, AudioCaptureClient capture, PcmRecording recording, AutoResetEvent captureReady,
        ExclusiveSignalWriter? renderer, AutoResetEvent renderReady, ProbeReport report, CancellationToken cancellation)
    {
        WaitHandle[] handles = renderer is null
            ? [cancellation.WaitHandle, captureReady]
            : [cancellation.WaitHandle, captureReady, renderReady];
        var timer = Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(options.Seconds);
        if (renderer is not null) deadline += MaximumRenderWait;
        TimeSpan? finishAt = null;
        try
        {
            while (timer.Elapsed < (finishAt ?? deadline))
            {
                var ready = WaitHandle.WaitAny(handles, 50);
                cancellation.ThrowIfCancellationRequested();
                if (ready == 1) report.CaptureEvents++;
                if (ready == 1 || (!options.ExclusiveCapture && ready == WaitHandle.WaitTimeout))
                {
                    var previousCount = report.RecordedFrames;
                    if (options.ExclusiveCapture) ReadCapturePacket(capture, recording, report);
                    else while (!cancellation.IsCancellationRequested && capture.GetNextPacketSize() > 0 &&
                        ReadCapturePacket(capture, recording, report)) { }
                    if (report.RecordedFrames > previousCount && report.RenderStarted) report.StreamsOverlapped = true;
                }
                if (ready == 2)
                {
                    report.RenderEvents++;
                    renderer!.WriteNextBuffer();
                    report.SyntheticFramesSubmitted = renderer.SignalFramesSubmitted;
                    if (renderer.SubmittedAll) finishAt ??= timer.Elapsed + renderer.BufferDuration + RecordingTail;
                }
            }
            if (renderer is { SubmittedAll: false }) throw new TimeoutException("Exclusive playback did not deliver the full stimulus.");
        }
        finally { report.CaptureElapsedMilliseconds = timer.Elapsed.TotalMilliseconds; }
    }

    private static bool ReadCapturePacket(AudioCaptureClient capture, PcmRecording recording, ProbeReport report)
    {
        var pointer = capture.GetBuffer(out var frames, out var flags, out var devicePosition, out var qpcPosition);
        if (frames == 0) return false;
        try
        {
            var validTimestamp = !flags.HasFlag(AudioClientBufferFlags.TimestampError);
            if (validTimestamp)
            {
                report.FirstCaptureDevicePosition ??= devicePosition;
                report.FirstCaptureQpc100ns ??= qpcPosition;
                report.LastCaptureDevicePosition = devicePosition;
                report.LastCaptureQpc100ns = qpcPosition;
            }
            else report.TimestampErrorPackets++;
            report.CapturePackets++;
            if (flags.HasFlag(AudioClientBufferFlags.DataDiscontinuity)) report.DiscontinuityPackets++;
            var silent = flags.HasFlag(AudioClientBufferFlags.Silent);
            if (silent) report.SilentFrames += frames;
            var written = recording.Append(pointer, frames, silent);
            report.RecordedFrames += written;
            report.CaptureFramesDroppedByProbe += frames - written;
            return true;
        }
        finally { capture.ReleaseBuffer(frames); }
    }

    private static AudioClient OpenSharedCapture(MMDevice device, EventWaitHandle ready)
    {
        var client = device.AudioClient;
        try
        {
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 0, 0, client.MixFormat, Guid.Empty);
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static AudioClient OpenExclusive(MMDevice device, WaveFormat format, EventWaitHandle ready)
    {
        var client = device.AudioClient;
        try
        {
            if (!client.IsFormatSupported(AudioClientShareMode.Exclusive, format))
                throw new COMException($"{device.FriendlyName} rejected the requested exclusive format.", unchecked((int)0x88890008));
            try { InitializeExclusive(client, format, client.DefaultDevicePeriod); }
            catch (COMException ex) when (ex.HResult == BufferSizeNotAligned)
            {
                var period = checked((long)Math.Round(client.BufferSize * 10_000_000d / format.SampleRate));
                client.Dispose();
                client = device.AudioClient;
                InitializeExclusive(client, format, period);
            }
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static void InitializeExclusive(AudioClient client, WaveFormat format, long period) =>
        client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, format, Guid.Empty);

    private static void TryStop(AudioClient client, string stage, ProbeReport report)
    {
        try { client.Stop(); }
        catch (Exception ex) { report.Fail(stage, ex); }
    }

    private static MMDevice GetDevice(MMDeviceEnumerator enumerator, string id, DataFlow flow)
    {
        var device = enumerator.GetDevice(id);
        if (device.DataFlow == flow && device.State == DeviceState.Active) return device;
        device.Dispose();
        throw new ArgumentException($"The specified endpoint is not an active {flow} endpoint.");
    }

    private static EndpointDescription Describe(MMDevice device, bool includeMixFormat = false)
    {
        var descriptor = new EndpointDescription(device.ID, device.FriendlyName, device.DataFlow.ToString(), null, null);
        if (!includeMixFormat) return descriptor;
        try
        {
            using var client = device.AudioClient;
            return descriptor with { MixFormat = PcmFormat.Describe(client.MixFormat) };
        }
        catch (Exception ex) { return descriptor with { FormatError = $"0x{ex.HResult:X8}: {ex.Message}" }; }
    }

    private sealed class ExclusiveSignalWriter
    {
        private readonly AudioRenderClient render;
        private readonly ProbeSignal signal;
        private readonly byte[] scratch;
        private readonly int bufferFrames;
        private int bytesSubmitted;

        internal ExclusiveSignalWriter(AudioClient client, ProbeSignal signal)
        {
            render = client.AudioRenderClient;
            this.signal = signal;
            bufferFrames = client.BufferSize;
            scratch = new byte[checked(bufferFrames * signal.Format.BlockAlign)];
        }

        internal bool SubmittedAll => bytesSubmitted == signal.Data.Length;
        internal int SignalFramesSubmitted => bytesSubmitted / signal.Format.BlockAlign;
        internal TimeSpan BufferDuration => TimeSpan.FromSeconds(bufferFrames / (double)signal.Format.SampleRate);

        internal void WriteNextBuffer()
        {
            var pointer = render.GetBuffer(bufferFrames);
            var audioBytes = Math.Min(scratch.Length, signal.Data.Length - bytesSubmitted);
            if (audioBytes == 0)
            {
                render.ReleaseBuffer(bufferFrames, AudioClientBufferFlags.Silent);
                return;
            }
            if (audioBytes == scratch.Length)
                Marshal.Copy(signal.Data, bytesSubmitted, pointer, audioBytes);
            else
            {
                signal.Data.AsSpan(bytesSubmitted, audioBytes).CopyTo(scratch);
                scratch.AsSpan(audioBytes).Clear();
                Marshal.Copy(scratch, 0, pointer, scratch.Length);
            }
            render.ReleaseBuffer(bufferFrames, AudioClientBufferFlags.None);
            bytesSubmitted += audioBytes;
        }
    }
}

internal sealed class PcmRecording
{
    internal PcmRecording(WaveFormat waveFormat, PcmFormat format, int maximumSeconds)
    {
        WaveFormat = waveFormat;
        Format = format;
        if (!format.SupportedPcm) throw new NotSupportedException("The recording endpoint did not expose supported PCM.");
        var capacity = checked((long)format.SampleRate * format.BlockAlign * maximumSeconds);
        if (capacity > 96 * 1024 * 1024) throw new ArgumentException("Recording would exceed 96 MiB; use a shorter duration.");
        Buffer = new byte[(int)capacity];
    }

    internal WaveFormat WaveFormat { get; }
    internal PcmFormat Format { get; }
    internal byte[] Buffer { get; }
    internal int ByteCount { get; private set; }

    internal int Append(IntPtr source, int frames, bool silent)
    {
        var bytes = Math.Min(Buffer.Length - ByteCount, checked(frames * Format.BlockAlign));
        if (bytes == 0) return 0;
        if (silent) Buffer.AsSpan(ByteCount, bytes).Clear();
        else
        {
            if (source == IntPtr.Zero) throw new InvalidOperationException("WASAPI returned a null buffer for non-silent data.");
            Marshal.Copy(source, Buffer, ByteCount, bytes);
        }
        ByteCount += bytes;
        return bytes / Format.BlockAlign;
    }
}
