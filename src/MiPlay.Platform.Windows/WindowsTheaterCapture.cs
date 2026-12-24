using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using MiPlay.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace MiPlay.Platform.Windows;

public sealed record TheaterCaptureEndpoint(string Id, string Name)
{
    public bool IsLoopback { get; init; }
    public int Channels { get; init; }
    public int SampleRate { get; init; }
    public int BitDepth { get; init; }
    public uint ChannelMask { get; init; }
}
public enum TheaterCaptureMode { EndpointFormat, Exclusive51, Exclusive51Side, Exclusive71 }
public sealed record TheaterCaptureReading(
    int SampleRate, int BitDepth, uint ChannelMask, IReadOnlyList<TheaterChannel> Channels,
    IReadOnlyList<float> Peaks, long Discontinuities, long ClippedSamples, double MaximumProcessingMilliseconds)
{
    // Peaks on the canonical 7.1 bus, after the selected surround processing and before speaker routing.
    public IReadOnlyList<float> BusPeaks { get; init; } = [];
    public TheaterAmbienceTarget AmbienceTarget { get; init; }
    public uint? SourceChannelMask { get; init; }
    public bool LayoutAssumed { get; init; }
    public bool IsLoopback { get; init; }
    public long InputDiscontinuityFlags { get; init; }
    public long DroppedCaptureBlocks { get; init; }
    public long CaptureReopenAttempts { get; init; }
    public double MaximumReadGapMilliseconds { get; init; }
    public double MaximumDevicePositionGapMilliseconds { get; init; }
    public double WindowProcessingPeakMilliseconds { get; init; }
    public double CaptureCapacityMilliseconds { get; init; }
    public int CapturePollMilliseconds { get; init; }
    public int CaptureWaitTimeouts { get; init; }
}

/// <summary>Reads recording PCM or a playback endpoint's raw loopback PCM without a stereo adapter.</summary>
public static class WindowsTheaterCapture
{
    public static IReadOnlyList<TheaterCaptureEndpoint> GetEndpoints()
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<TheaterCaptureEndpoint>();
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                var kind = flow == DataFlow.Render ? "播放端回环" : "录音端";
                try
                {
                    using var client = device.AudioClient;
                    var format = client.MixFormat;
                    var mask = TheaterPcmDecoder.GetChannelMask(format);
                    var layout = mask == 0 && format.Channels > 2 ? " · 未声明声道位置" : "";
                    var unsupported = format.Channels > 8 ? " · 暂不支持超过8声道" : "";
                    result.Add(new(device.ID, $"{device.FriendlyName} · {kind} · {format.Channels}声道 / {format.SampleRate} Hz{layout}{unsupported}")
                    { IsLoopback = flow == DataFlow.Render, Channels = format.Channels, SampleRate = format.SampleRate,
                        BitDepth = format.BitsPerSample, ChannelMask = mask });
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException)
                { result.Add(new(device.ID, $"{device.FriendlyName} · {kind} · 格式暂不可用") { IsLoopback = flow == DataFlow.Render }); }
            }
        }
        return result.OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static IAsyncEnumerable<TheaterAudioBlock> ReadSystemAsync(string endpointId, float strength,
        Action<TheaterCaptureReading>? reading = null, TheaterCaptureMode mode = TheaterCaptureMode.EndpointFormat,
        CancellationToken token = default, TheaterSurroundMode surroundMode = TheaterSurroundMode.All,
        bool routePlaybackEndpoint = false) => ReadWithRouteLeaseAsync(
            ReadAsync(endpointId, strength, reading, mode, token, surroundMode),
            routePlaybackEndpoint ? () => WindowsDefaultRouteCoordinator.Shared.Acquire(endpointId) : null, token);

    /// <summary>Applies processing to normalized source PCM before any surround generation or speaker routing.</summary>
    public static IAsyncEnumerable<TheaterAudioBlock> ReadSystemProcessedAsync(string endpointId, float strength,
        Func<TheaterAudioBlock, TheaterAudioBlock> preprocess,
        Action<TheaterCaptureReading>? reading = null, TheaterCaptureMode mode = TheaterCaptureMode.EndpointFormat,
        CancellationToken token = default, TheaterSurroundMode surroundMode = TheaterSurroundMode.All,
        bool routePlaybackEndpoint = false, TheaterPlaybackScene? scene = null) => ReadWithRouteLeaseAsync(
            ReadProcessedAsync(endpointId, strength, preprocess, reading, mode, token, surroundMode, scene),
            routePlaybackEndpoint ? () => WindowsDefaultRouteCoordinator.Shared.Acquire(endpointId) : null, token);

    public static IAsyncEnumerable<TheaterAudioBlock> ReadSystemSceneAsync(string endpointId, TheaterPlaybackScene scene,
        Func<TheaterAudioBlock, TheaterAudioBlock> preprocess, Action<TheaterCaptureReading>? reading = null,
        CancellationToken token = default, bool routePlaybackEndpoint = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(preprocess);
        return ReadWithRouteLeaseAsync(
            ReadCoreAsync(endpointId, 0, preprocess, reading, TheaterCaptureMode.EndpointFormat, token,
                TheaterSurroundMode.Original, scene),
            routePlaybackEndpoint ? () => WindowsDefaultRouteCoordinator.Shared.Acquire(endpointId) : null, token);
    }

    internal static async IAsyncEnumerable<TheaterAudioBlock> ReadWithRouteLeaseAsync(
        IAsyncEnumerable<TheaterAudioBlock> source, Func<IDisposable>? acquire,
        [EnumeratorCancellation] CancellationToken token = default, TimeProvider? timeProvider = null)
    {
        token.ThrowIfCancellationRequested();
        using var lease = acquire?.Invoke();
        if (lease is not WindowsDefaultRouteLease route)
        {
            await foreach (var block in source.WithCancellation(token).ConfigureAwait(false))
                yield return block;
            yield break;
        }

        using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
        var routeFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = WatchRouteAsync(route, timeProvider ?? TimeProvider.System, active, routeFailure);
        try
        {
            await using var reader = source.GetAsyncEnumerator(active.Token);
            while (true)
            {
                bool moved;
                try { moved = await reader.MoveNextAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && routeFailure.Task.IsCompletedSuccessfully)
                {
                    ExceptionDispatchInfo.Throw(routeFailure.Task.Result);
                    throw;
                }
                token.ThrowIfCancellationRequested();
                if (routeFailure.Task.IsCompletedSuccessfully) ExceptionDispatchInfo.Throw(routeFailure.Task.Result);
                if (!moved) break;
                yield return reader.Current;
            }
        }
        finally
        {
            await active.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
        }
    }

    private static async Task WatchRouteAsync(WindowsDefaultRouteLease route, TimeProvider timeProvider,
        CancellationTokenSource active, TaskCompletionSource<Exception> failure)
    {
        // Route validation calls Core Audio. Keep it independent of capture reads and rate-limit the probe.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(active.Token).ConfigureAwait(false))
            {
                if (!route.IsCurrent)
                    throw new InvalidOperationException("系统默认输出已改变，请停止投放并重新选择虚拟音频设备。");
            }
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (active.IsCancellationRequested) return;
            failure.TrySetResult(error);
            await active.CancelAsync().ConfigureAwait(false);
        }
    }

    internal static AudioClientStreamFlags GetStreamFlags(DataFlow flow, bool exclusive)
    {
        if (flow is not (DataFlow.Render or DataFlow.Capture)) throw new ArgumentOutOfRangeException(nameof(flow));
        if (flow == DataFlow.Render && exclusive) throw new NotSupportedException("播放端回环使用共享模式，不能独占采集。");
        return AudioClientStreamFlags.EventCallback | (flow == DataFlow.Render ? AudioClientStreamFlags.Loopback : 0);
    }

    public static IAsyncEnumerable<TheaterAudioBlock> ReadAsync(
        string endpointId, float surroundStrength, Action<TheaterCaptureReading>? onReading = null,
        TheaterCaptureMode mode = TheaterCaptureMode.EndpointFormat,
        CancellationToken cancellationToken = default,
        TheaterSurroundMode surroundMode = TheaterSurroundMode.All) =>
        ReadCoreAsync(endpointId, surroundStrength, null, onReading, mode, cancellationToken, surroundMode);

    public static IAsyncEnumerable<TheaterAudioBlock> ReadProcessedAsync(
        string endpointId, float surroundStrength, Func<TheaterAudioBlock, TheaterAudioBlock> preprocess,
        Action<TheaterCaptureReading>? onReading = null, TheaterCaptureMode mode = TheaterCaptureMode.EndpointFormat,
        CancellationToken cancellationToken = default, TheaterSurroundMode surroundMode = TheaterSurroundMode.All,
        TheaterPlaybackScene? scene = null)
    {
        ArgumentNullException.ThrowIfNull(preprocess);
        return ReadCoreAsync(endpointId, surroundStrength, preprocess, onReading, mode, cancellationToken, surroundMode, scene);
    }

    private static async IAsyncEnumerable<TheaterAudioBlock> ReadCoreAsync(
        string endpointId, float surroundStrength, Func<TheaterAudioBlock, TheaterAudioBlock>? preprocess,
        Action<TheaterCaptureReading>? onReading, TheaterCaptureMode mode,
        [EnumeratorCancellation] CancellationToken cancellationToken, TheaterSurroundMode surroundMode,
        TheaterPlaybackScene? scene = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queue = Channel.CreateBounded<TheaterAudioBlock>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = true
        });
        // Keep the blocking WASAPI loop off the pool used for encoding, control traffic and UI updates.
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                using var schedule = TheaterCaptureScheduling.Enter();
                CaptureWithRecovery(endpointId, surroundStrength, mode, surroundMode, preprocess, scene, queue.Writer, onReading, stop.Token);
                queue.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                queue.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        try
        {
            await foreach (var block in queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return block;
        }
        finally
        {
            stop.Cancel();
            await worker.ConfigureAwait(false);
        }
    }

    private static void CaptureWithRecovery(string endpointId, float strength, TheaterCaptureMode mode, TheaterSurroundMode surroundMode,
        Func<TheaterAudioBlock, TheaterAudioBlock>? preprocess, TheaterPlaybackScene? scene,
        ChannelWriter<TheaterAudioBlock> output, Action<TheaterCaptureReading>? reading, CancellationToken token)
    {
        var progress = new CaptureProgress();
        for (var retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            var before = progress.NextSample;
            try
            {
                Capture(endpointId, strength, mode, surroundMode, preprocess, scene, output, reading, progress, token);
                return;
            }
            catch (COMException ex) when ((uint)ex.HResult is 0x88890004 or 0x88890010 or 0x88890026)
            {
                if (progress.NextSample - before > TheaterAudioBlock.SampleRate) retry = 0;
                if (retry >= 4) throw;
                progress.ReopenAttempts++;
                progress.PendingDiscontinuity = true;
                if (progress.OutputChannels is { } channels)
                {
                    const int frames = TheaterAudioBlock.SampleRate / 10;
                    var gap = new TheaterAudioBlock(progress.NextSample, channels, new float[frames * channels.Count], true);
                    if (output.TryWrite(gap)) progress.NextSample += frames;
                }
                if (token.WaitHandle.WaitOne(100)) return;
            }
        }
    }

    private static void Capture(string endpointId, float strength, TheaterCaptureMode mode, TheaterSurroundMode surroundMode,
        Func<TheaterAudioBlock, TheaterAudioBlock>? preprocess, TheaterPlaybackScene? scene,
        ChannelWriter<TheaterAudioBlock> output, Action<TheaterCaptureReading>? onReading, CaptureProgress progress, CancellationToken token)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        if (device.DataFlow is not (DataFlow.Capture or DataFlow.Render) || device.State != DeviceState.Active)
            throw new InvalidOperationException("所选音频输入端点不可用。");
        var loopback = device.DataFlow == DataFlow.Render;
        using var ready = new AutoResetEvent(false);
        var requested = (loopback ? TheaterCaptureMode.EndpointFormat : mode) switch
        {
            TheaterCaptureMode.Exclusive51 => new WaveFormatExtensible(48_000, 16, 6, 0x3F),
            TheaterCaptureMode.Exclusive51Side => new WaveFormatExtensible(48_000, 16, 6, 0x60F),
            TheaterCaptureMode.Exclusive71 => new WaveFormatExtensible(48_000, 16, 8, 0x63F),
            _ => null
        };
        using var client = OpenClient(device, requested, out var format, out var pollMs);
        var capacityMs = client.BufferSize * 1000d / format.SampleRate;
        var decoder = new TheaterPcmDecoder(format, ReadPhysicalSpeakers(device), loopback ? GetExplicitLoopbackLayout(format.Channels, mode) : 0);
        if (pollMs == 0) client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        var capture = client.AudioCaptureClient;
        var wake = new[] { ready, token.WaitHandle };
        Func<TheaterAudioBlock, TheaterAudioBlock> process = scene is null
            ? new TheaterSurroundProcessor(strength, surroundMode).Process : scene.Process;
        var peaks = new float[decoder.Channels.Count];
        var busPeaks = new float[TheaterAudioBlock.Surround71Layout.Count];
        var ambienceTarget = TheaterAmbienceTarget.None;
        var meter = Stopwatch.StartNew();
        long clippedSamples = 0;
        double maximumProcessing = 0, windowProcessingPeak = 0;
        long? lastPacketReadAt = null, expectedDevicePosition = null;
        double maximumReadGap = 0, maximumDevicePositionGap = 0;
        var waitTimeouts = 0;
        client.Start();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var exclusivePacket = false;
                if (pollMs > 0)
                {
                    if (token.WaitHandle.WaitOne(pollMs)) break;
                }
                else
                {
                    var signal = WaitHandle.WaitAny(wake, 500);
                    if (signal == 1) break;
                    if (signal == WaitHandle.WaitTimeout) waitTimeouts++;
                    exclusivePacket = requested is not null && signal == 0;
                }
                while (!token.IsCancellationRequested && (requested is null ? capture.GetNextPacketSize() > 0 : exclusivePacket))
                {
                    exclusivePacket = false;
                    var samples = capture.GetBuffer(out var frames, out var flags, out var devicePosition, out _);
                    float[] pcm;
                    try
                    {
                        if (frames > 0 && onReading is not null)
                        {
                            var readAt = Stopwatch.GetTimestamp();
                            if (lastPacketReadAt is { } last)
                                maximumReadGap = Math.Max(maximumReadGap, Stopwatch.GetElapsedTime(last, readAt).TotalMilliseconds);
                            lastPacketReadAt = readAt;

                            if ((flags & AudioClientBufferFlags.TimestampError) == 0 &&
                                devicePosition >= 0 && devicePosition <= long.MaxValue - frames)
                            {
                                if (expectedDevicePosition is { } expected)
                                {
                                    var gap = devicePosition - expected;
                                    // Disregard implausible position jumps from drivers resetting their counters.
                                    if (gap > 0 && gap <= format.SampleRate * 10L)
                                        maximumDevicePositionGap = Math.Max(maximumDevicePositionGap, gap * 1000d / format.SampleRate);
                                }
                                expectedDevicePosition = devicePosition + frames;
                            }
                            else expectedDevicePosition = null;
                        }
                        pcm = decoder.Decode(samples, frames, (flags & AudioClientBufferFlags.Silent) != 0);
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                    var started = Stopwatch.GetTimestamp();
                    if (frames == 0) break;
                    if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 && progress.NextSample > 0)
                    {
                        decoder.Reset();
                        progress.InputFlags++;
                        progress.PendingDiscontinuity = true;
                    }
                    for (var channel = 0; channel < peaks.Length; channel++)
                    {
                        for (var sample = channel; sample < pcm.Length; sample += peaks.Length)
                        {
                            var magnitude = Math.Abs(pcm[sample]);
                            peaks[channel] = Math.Max(peaks[channel], magnitude);
                            if (magnitude > 1) clippedSamples++;
                        }
                    }
                    var normalized = decoder.Normalize(pcm);
                    if (normalized.Length > 0)
                    {
                        var source = new TheaterAudioBlock(progress.NextSample, decoder.Channels, normalized, progress.PendingDiscontinuity);
                        var block = process(ApplyPreprocess(source, preprocess));
                        progress.OutputChannels = block.Channels;
                        ambienceTarget = block.AmbienceTarget;
                        if (onReading is not null)
                        {
                            for (var ch = 0; ch < busPeaks.Length; ch++)
                                for (var i = ch; i < block.InterleavedSamples.Length; i += busPeaks.Length)
                                    busPeaks[ch] = Math.Max(busPeaks[ch], Math.Abs(block.InterleavedSamples[i]));
                        }
                        progress.PendingDiscontinuity = !output.TryWrite(block);
                        if (progress.PendingDiscontinuity) progress.DroppedBlocks++;
                        else progress.NextSample += block.FrameCount;
                    }
                    windowProcessingPeak = Math.Max(windowProcessingPeak, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    maximumProcessing = Math.Max(maximumProcessing, windowProcessingPeak);
                    if (onReading is not null && meter.ElapsedMilliseconds >= 200)
                    {
                        onReading(new(format.SampleRate, format.BitsPerSample, decoder.Mask, decoder.Channels,
                            peaks.ToArray(), progress.Discontinuities, clippedSamples, maximumProcessing)
                            { BusPeaks = busPeaks.ToArray(), SourceChannelMask = decoder.SourceMask, AmbienceTarget = ambienceTarget,
                                LayoutAssumed = decoder.LayoutAssumed, IsLoopback = loopback,
                                InputDiscontinuityFlags = progress.InputFlags, DroppedCaptureBlocks = progress.DroppedBlocks,
                                CaptureReopenAttempts = progress.ReopenAttempts, CaptureWaitTimeouts = waitTimeouts,
                                CaptureCapacityMilliseconds = capacityMs, CapturePollMilliseconds = pollMs,
                                WindowProcessingPeakMilliseconds = windowProcessingPeak,
                                MaximumReadGapMilliseconds = maximumReadGap,
                                MaximumDevicePositionGapMilliseconds = maximumDevicePositionGap });
                        Array.Clear(peaks);
                        Array.Clear(busPeaks);
                        maximumReadGap = maximumDevicePositionGap = windowProcessingPeak = 0;
                        waitTimeouts = 0;
                        meter.Restart();
                    }
                }
            }
        }
        finally
        {
            try { client.Stop(); }
            catch (COMException) { }
        }
    }

    internal static TheaterAudioBlock ApplyPreprocess(TheaterAudioBlock source,
        Func<TheaterAudioBlock, TheaterAudioBlock>? preprocess)
    {
        if (preprocess is null) return source;
        var result = preprocess(source);
        if (result is null || result.FirstSample != source.FirstSample || result.Discontinuity != source.Discontinuity ||
            result.InterleavedSamples.Length != source.InterleavedSamples.Length || !result.Channels.SequenceEqual(source.Channels))
            throw new InvalidDataException("采集处理必须保留原始声道、帧数和采样时间。");
        return result;
    }

    // Shared event streams require zero duration. Polling lets loopback retain a scheduling
    // burst in the endpoint buffer while we drain all available packets on each short wake.
    internal static (AudioClientStreamFlags Flags, long Duration100ns, int PollMs) SharedPlan(
        DataFlow flow, bool fallback = false) =>
        flow == DataFlow.Render && !fallback
            ? (AudioClientStreamFlags.Loopback, 100 * TimeSpan.TicksPerMillisecond, 5)
            : (GetStreamFlags(flow, false), 0, 0);

    private static AudioClient OpenClient(MMDevice device, WaveFormat? requested, out WaveFormat format, out int pollMs)
    {
        pollMs = 0;
        var client = device.AudioClient;
        try
        {
            format = requested ?? client.MixFormat;
            if (requested is null)
            {
                var plan = SharedPlan(device.DataFlow);
                try
                {
                    client.Initialize(AudioClientShareMode.Shared, plan.Flags, plan.Duration100ns, 0, format, Guid.Empty);
                    pollMs = plan.PollMs;
                }
                catch (COMException) when (plan.PollMs > 0)
                {
                    client.Dispose();
                    client = device.AudioClient;
                    format = client.MixFormat;
                    var fallback = SharedPlan(device.DataFlow, fallback: true);
                    client.Initialize(AudioClientShareMode.Shared, fallback.Flags, fallback.Duration100ns, 0, format, Guid.Empty);
                }
            }
            else
            {
                if (!client.IsFormatSupported(AudioClientShareMode.Exclusive, format))
                    throw new NotSupportedException("这个录音端不支持所选的独占 PCM 格式。");
                try { InitializeExclusive(client, format, client.DefaultDevicePeriod); }
                catch (COMException ex) when ((uint)ex.HResult == 0x88890019)
                {
                    var period = (long)Math.Round(client.BufferSize * 10_000_000d / format.SampleRate);
                    client.Dispose();
                    client = device.AudioClient;
                    InitializeExclusive(client, format, period);
                }
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static void InitializeExclusive(AudioClient client, WaveFormat format, long period) =>
        client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, format, Guid.Empty);

    internal static uint GetExplicitLoopbackLayout(int channels, TheaterCaptureMode mode)
    {
        var mask = mode switch { TheaterCaptureMode.Exclusive51 => 0x3Fu,
            TheaterCaptureMode.Exclusive51Side => 0x60Fu, TheaterCaptureMode.Exclusive71 => 0x63Fu, _ => 0u };
        if (mask != 0 && BitOperations.PopCount(mask) != channels)
            throw new NotSupportedException($"播放端当前实际为{channels}声道，所选布局声道数不匹配；请选择跟随播放端格式。");
        return mask;
    }

    private static uint ReadPhysicalSpeakers(MMDevice device)
    {
        try
        {
            var property = device.Properties[new PropertyKey(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 3)];
            return property.Value is { } value ? Convert.ToUInt32(value) : 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or OverflowException or FormatException) { return 0; }
    }

    private sealed class CaptureProgress
    {
        internal long NextSample;
        internal bool PendingDiscontinuity;
        internal long InputFlags, DroppedBlocks, ReopenAttempts;
        internal long Discontinuities => InputFlags + DroppedBlocks + ReopenAttempts;
        internal IReadOnlyList<TheaterChannel>? OutputChannels;
    }
}

internal sealed class TheaterPcmDecoder
{
    private static readonly (uint Mask, TheaterChannel Channel)[] WindowsLayout =
    [
        (0x001, TheaterChannel.FrontLeft), (0x002, TheaterChannel.FrontRight),
        (0x004, TheaterChannel.FrontCenter), (0x008, TheaterChannel.LowFrequency),
        (0x010, TheaterChannel.BackLeft), (0x020, TheaterChannel.BackRight),
        (0x100, TheaterChannel.BackCenter), (0x200, TheaterChannel.SideLeft), (0x400, TheaterChannel.SideRight)
    ];
    private readonly WaveFormat format;
    private readonly bool floatSamples;
    private readonly WdlResampler? resampler;
    private byte[] bytes = [];
    public IReadOnlyList<TheaterChannel> Channels { get; }
    public uint Mask { get; }
    public uint SourceMask { get; }
    public bool LayoutAssumed { get; }

    internal TheaterPcmDecoder(WaveFormat format, uint endpointSpeakers = 0, uint explicitLayout = 0)
    {
        this.format = format;
        if (format.Channels is < 1 or > 8 || format.SampleRate is < 8_000 or > 384_000)
            throw new NotSupportedException("家庭影院支持最多八个 PCM 声道。");
        var standard = format;
        Mask = SourceMask = GetChannelMask(format);
        if (format is WaveFormatExtensible extensible)
        {
            standard = extensible.ToStandardWaveFormat();
        }
        if (Mask == 0 && format.Channels <= 2) Mask = format.Channels == 2 ? 3u : 4u;
        if (Mask == 0 && BitOperations.PopCount(endpointSpeakers) == format.Channels) Mask = endpointSpeakers;
        if (Mask == 0 && explicitLayout != 0 && BitOperations.PopCount(explicitLayout) == format.Channels)
        { Mask = explicitLayout; LayoutAssumed = true; }
        if (Mask == 0 && format.Channels == 8) { Mask = 0x63F; LayoutAssumed = true; }
        Channels = Array.AsReadOnly(WindowsLayout.Where(pair => (Mask & pair.Mask) != 0)
            .Select(pair => pair.Channel).ToArray());
        if (BitOperations.PopCount(Mask) != format.Channels || Channels.Count != format.Channels)
            throw new NotSupportedException($"输入的{format.Channels}声道布局不可识别（0x{Mask:X}），请指定相同声道数的5.1/7.1布局。");
        floatSamples = standard.Encoding == WaveFormatEncoding.IeeeFloat;
        if (!(floatSamples && format.BitsPerSample == 32) &&
            !(standard.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 16 or 24 or 32))
            throw new NotSupportedException("录音端必须提供未压缩的 PCM。");
        if (format.BlockAlign != format.Channels * format.BitsPerSample / 8)
            throw new NotSupportedException("录音端的 PCM 数据对齐方式不受支持。");
        if (format.SampleRate != TheaterAudioBlock.SampleRate)
        {
            resampler = new();
            resampler.SetMode(true, 0, true, 64, 32);
            resampler.SetFeedMode(true);
            resampler.SetRates(format.SampleRate, TheaterAudioBlock.SampleRate);
        }
    }

    internal static uint GetChannelMask(WaveFormat format)
    {
        if (format is not WaveFormatExtensible) return 0;
        var pointer = WaveFormat.MarshalToPtr(format);
        try { return unchecked((uint)Marshal.ReadInt32(pointer, 20)); }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal void Reset() => resampler?.Reset();

    internal float[] Decode(nint data, int frames, bool silent)
    {
        var result = new float[checked(frames * Channels.Count)];
        if (silent || frames == 0) return result;
        var length = checked(frames * format.BlockAlign);
        if (bytes.Length < length) bytes = new byte[length];
        Marshal.Copy(data, bytes, 0, length);
        var step = format.BitsPerSample / 8;
        for (var i = 0; i < result.Length; i++)
        {
            var sample = bytes.AsSpan(i * step, step);
            var value = step switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
                _ when floatSamples => BinaryPrimitives.ReadSingleLittleEndian(sample),
                _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f
            };
            result[i] = float.IsFinite(value) ? value : 0;
        }
        return result;
    }

    internal float[] Normalize(float[] input)
    {
        if (resampler is null) return input;
        var channels = Channels.Count;
        var frames = input.Length / channels;
        var prepared = resampler.ResamplePrepare(frames, channels, out var buffer, out var offset);
        if (prepared != frames) throw new InvalidOperationException("多声道重采样无法接收采集帧。");
        input.CopyTo(buffer, offset);
        var capacity = checked((int)Math.Ceiling((double)frames * TheaterAudioBlock.SampleRate / format.SampleRate) + 64);
        var result = new float[checked(capacity * channels)];
        var produced = resampler.ResampleOut(result, 0, frames, capacity, channels);
        Array.Resize(ref result, produced * channels);
        return result;
    }
}
