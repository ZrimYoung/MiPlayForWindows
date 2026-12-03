using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MiPlay.Platform.Windows;

/// <summary>Plays the stereo theater mix to one explicitly selected Windows playback endpoint.</summary>
public sealed class WindowsTheaterLocalOutput : IWindowsTheaterLocalOutput
{
    private static readonly PropertyKey AdapterEnumerator = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);
    private static readonly PropertyKey AdapterInstance = new(new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"), 2);
    private static readonly string[] VirtualDeviceNames =
        ["virtual", "虚拟", "虛擬", "VB-Audio", "Voicemeeter", "Nahimic Easy Surround", "Nahimic mirroring", "Remote Audio"];

    private readonly object gate = new();
    private readonly string endpointId;
    private readonly string? captureEndpointId;
    private readonly TheaterStereoMix mix;
    private readonly TheaterStereoDelay buffer;
    private TheaterStereoMixer? mixer;
    private IReadOnlyList<TheaterChannel>? mixerLayout;
    private TheaterStereoFrame[] mixedFrames = [];
    private MMDevice? device;
    private WasapiOut? output;
    private Exception? outputFailure;
    private bool disposed;

    public WindowsTheaterLocalOutput(string endpointId, TheaterStereoMix mix, int delayMilliseconds, int volume,
        string? captureEndpointId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        ArgumentNullException.ThrowIfNull(mix);
        if (StringComparer.OrdinalIgnoreCase.Equals(endpointId, captureEndpointId))
            throw new InvalidOperationException("本地播放和采集不能使用同一个端点。");

        this.endpointId = endpointId;
        this.captureEndpointId = captureEndpointId;
        this.mix = mix;
        buffer = new(delayMilliseconds, volume);
    }

    public static IReadOnlyList<TheaterCaptureEndpoint> GetPlaybackEndpoints()
    {
        using var enumerator = new MMDeviceEnumerator();
        var endpoints = new List<TheaterCaptureEndpoint>();
        foreach (var candidate in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (candidate)
            {
                if (IsLocalPlaybackDevice(candidate)) endpoints.Add(new(candidate.ID, candidate.FriendlyName));
            }
        }

        return endpoints.OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public void Push(TheaterAudioBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var channels = block.Channels.Count;
        if (channels == 0 || block.InterleavedSamples.Length % channels != 0)
            throw new ArgumentException("本地监听收到无效的 PCM 声道数据。", nameof(block));
        if (block.FrameCount == 0) return;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Volatile.Read(ref outputFailure) is { } failure)
                throw new InvalidOperationException("本地播放设备已停止，请重新选择设备后再试。", failure);

            var layoutChanged = mixerLayout is null || !mixerLayout.SequenceEqual(block.Channels);
            if (layoutChanged)
            {
                mixerLayout = block.Channels.ToArray();
                mixer = new(mix, mixerLayout);
            }

            var usableFrames = Math.Min(block.FrameCount, TheaterStereoDelay.CapacityFrames);
            var skippedFrames = block.FrameCount - usableFrames;
            if (mixedFrames.Length < usableFrames) mixedFrames = new TheaterStereoFrame[usableFrames];
            for (var frame = 0; frame < usableFrames; frame++)
            {
                var first = (skippedFrames + frame) * channels;
                mixer!.Mix(block.InterleavedSamples.AsSpan(first, channels), out var left, out var right);
                mixedFrames[frame] = new(left, right);
            }

            buffer.Push(mixedFrames.AsSpan(0, usableFrames), block.FirstSample + skippedFrames,
                block.Discontinuity, resetTimeline: layoutChanged || skippedFrames != 0);
            if (output is null) StartPlayback();
        }
    }

    public void SetDelay(int ms)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            buffer.SetDelay(ms);
        }
    }

    public void SetVolume(int percent)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            buffer.SetVolume(percent);
        }
    }

    private void StartPlayback()
    {
        using var enumerator = new MMDeviceEnumerator();
        var candidate = enumerator.GetDevice(endpointId);
        WasapiOut? player = null;
        try
        {
            if (!IsLocalPlaybackDevice(candidate))
                throw new InvalidOperationException("请选择可用的实体播放设备，避免将本地监听送回虚拟声卡。");

            if (!string.IsNullOrWhiteSpace(captureEndpointId))
            {
                using var captureDevice = enumerator.GetDevice(captureEndpointId);
                if (IsLoopbackSource(captureDevice) && ShareAdapter(candidate, captureDevice))
                    throw new InvalidOperationException("该播放设备会送回当前的回环或立体声混音采集，请选择另一个本地设备。");
            }

            player = new WasapiOut(candidate, AudioClientShareMode.Shared, useEventSync: true, latency: 30);
            player.PlaybackStopped += OnPlaybackStopped;
            player.Init(buffer);
            player.Play();
            device = candidate;
            output = player;
        }
        catch
        {
            try
            {
                if (player is not null)
                {
                    player.PlaybackStopped -= OnPlaybackStopped;
                    player.Dispose();
                }
            }
            finally { candidate.Dispose(); }
            throw;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is { } error) Interlocked.CompareExchange(ref outputFailure, error, null);
    }

    private static bool IsLocalPlaybackDevice(MMDevice candidate)
    {
        if (candidate.DataFlow != DataFlow.Render || candidate.State != DeviceState.Active) return false;
        candidate.Properties.TryGetValue<string>(AdapterEnumerator, out var enumeratorName);
        return !StringComparer.OrdinalIgnoreCase.Equals(enumeratorName, "ROOT")
            && !StringComparer.OrdinalIgnoreCase.Equals(enumeratorName, "SWD")
            && !VirtualDeviceNames.Any(name => candidate.DeviceFriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase)
                || candidate.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLoopbackSource(MMDevice capture)
    {
        if (capture.DataFlow == DataFlow.Render) return true;
        string[] loopbackNames = ["Stereo Mix", "Wave Out Mix", "What U Hear", "Loopback", "立体声混音", "立體聲混音", "回环", "回環"];
        return loopbackNames.Any(name => capture.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShareAdapter(MMDevice render, MMDevice capture)
    {
        render.Properties.TryGetValue<string>(AdapterInstance, out var renderAdapter);
        capture.Properties.TryGetValue<string>(AdapterInstance, out var captureAdapter);
        if (!string.IsNullOrWhiteSpace(renderAdapter) && !string.IsNullOrWhiteSpace(captureAdapter))
            return StringComparer.OrdinalIgnoreCase.Equals(renderAdapter, captureAdapter);

        return StringComparer.OrdinalIgnoreCase.Equals(render.DeviceFriendlyName, capture.DeviceFriendlyName);
    }

    public void Dispose()
    {
        WasapiOut? player;
        MMDevice? activeDevice;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            player = output;
            activeDevice = device;
            output = null;
            device = null;
        }

        try
        {
            if (player is not null)
            {
                player.PlaybackStopped -= OnPlaybackStopped;
                player.Dispose();
            }
        }
        finally { activeDevice?.Dispose(); }
    }
}

internal readonly record struct TheaterStereoFrame(float Left, float Right);

internal sealed class TheaterStereoDelay : IWaveProvider
{
    private const int FramesPerMillisecond = TheaterAudioBlock.SampleRate / 1000;
    private const int MaximumDelayMilliseconds = 2_000;
    private const int HeadroomFrames = 250 * FramesPerMillisecond;
    private const int StartupFrames = 35 * FramesPerMillisecond;
    private const int FadeFrames = 5 * FramesPerMillisecond;
    private const int MaximumConcealableGapFrames = 100 * FramesPerMillisecond;
    private const int InterpolationTaps = 16;
    private const int InterpolationHistory = InterpolationTaps / 2 - 1;
    private const int InterpolationPhases = 1024;
    private static readonly float[] InterpolationWeights = MakeInterpolationWeights();
    internal const int CapacityFrames = MaximumDelayMilliseconds * FramesPerMillisecond + HeadroomFrames;

    private readonly object gate = new();
    private readonly TheaterStereoFrame[] ring = new TheaterStereoFrame[CapacityFrames];
    private readonly Queue<long> spliceSamples = new();
    private readonly TheaterLocalClockRecovery clockRecovery = new();
    private int delayFrames;
    private int queuedFrames;
    private int head;
    private int pauseFrames;
    private float volume;
    private bool primed;
    private long? nextSample;
    private long headSample;
    private bool splice;
    private bool wasReadingAudio;
    private int fadeFramesRemaining;
    private TheaterStereoFrame fadeFrom;
    private TheaterStereoFrame lastFrame;
    private double readPhase;
    private int historyFrames;
    private long safetyDiscardedFrames;
    private int underflows;

    public TheaterStereoDelay(int delayMilliseconds, int volume)
    {
        delayFrames = ToDelayFrames(delayMilliseconds);
        this.volume = Math.Clamp(volume, 0, 100) / 100f;
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(TheaterAudioBlock.SampleRate, 2);
    internal int BufferedFrames { get { lock (gate) return queuedFrames; } }
    internal double ClockCorrectionPpm { get { lock (gate) return clockRecovery.CorrectionPpm; } }
    internal long SafetyDiscardedFrames { get { lock (gate) return safetyDiscardedFrames; } }
    internal int Underflows { get { lock (gate) return underflows; } }

    public void SetDelay(int milliseconds)
    {
        lock (gate)
        {
            var target = ToDelayFrames(milliseconds);
            var difference = target - delayFrames;
            delayFrames = target;
            if (difference == 0) return;
            clockRecovery.ChangeDelay(difference);
            if (!primed) return;

            if (difference > 0)
            {
                pauseFrames += difference;
            }
            else
            {
                var reduction = -difference;
                var canceledPause = Math.Min(pauseFrames, reduction);
                pauseFrames -= canceledPause;
                Trim(reduction - canceledPause, resetClock: false);
            }
        }
    }

    public void SetVolume(int percent)
    {
        lock (gate) volume = Math.Clamp(percent, 0, 100) / 100f;
    }

    public void Push(ReadOnlySpan<TheaterStereoFrame> frames, long firstSample, bool discontinuity, bool resetTimeline = false)
    {
        if (frames.IsEmpty) return;
        lock (gate)
        {
            var sampleGap = firstSample - (nextSample ?? firstSample);
            if (nextSample is null || resetTimeline || sampleGap < 0 || sampleGap > MaximumConcealableGapFrames)
            {
                ResetTimeline(firstSample);
                sampleGap = 0;
            }

            nextSample = firstSample + frames.Length;
            var gapFrames = (int)sampleGap;
            // A slow render device cannot accumulate an ever-growing offset.
            var queueLimit = delayFrames + HeadroomFrames;
            var excess = Math.Max(0L, (long)queuedFrames + gapFrames + frames.Length - queueLimit);
            if (excess > 0)
            {
                safetyDiscardedFrames += excess;
                var discardedBuffered = (int)Math.Min(queuedFrames, excess);
                Trim(discardedBuffered);
                var discardedIncoming = (int)(excess - discardedBuffered);
                if (discardedIncoming > 0)
                {
                    var discardedGap = Math.Min(gapFrames, discardedIncoming);
                    gapFrames -= discardedGap;
                    frames = frames[(discardedIncoming - discardedGap)..];
                    headSample += discardedIncoming;
                    splice = true;
                    readPhase = 0;
                    historyFrames = 0;
                    clockRecovery.Reset();
                }
            }

            // A capture flag can mark a join between two contiguous numbered blocks.
            // Keep the manual-delay queue and smooth the join when playback reaches it.
            if (gapFrames > 0)
            {
                spliceSamples.Enqueue(headSample + queuedFrames);
                AppendSilence(gapFrames);
            }
            if (discontinuity || gapFrames > 0) spliceSamples.Enqueue(headSample + queuedFrames);
            var tail = (head + queuedFrames) % ring.Length;
            var firstLength = Math.Min(frames.Length, ring.Length - tail);
            frames[..firstLength].CopyTo(ring.AsSpan(tail));
            frames[firstLength..].CopyTo(ring);
            queuedFrames += frames.Length;
            historyFrames = Math.Min(historyFrames, ring.Length - queuedFrames);
        }
    }

    private void ResetTimeline(long firstSample)
    {
        queuedFrames = head = pauseFrames = 0;
        headSample = firstSample;
        primed = false;
        splice = true;
        spliceSamples.Clear();
        readPhase = 0;
        historyFrames = 0;
        clockRecovery.Reset();
    }

    private void AppendSilence(int frames)
    {
        var tail = (head + queuedFrames) % ring.Length;
        var firstLength = Math.Min(frames, ring.Length - tail);
        ring.AsSpan(tail, firstLength).Clear();
        ring.AsSpan(0, frames - firstLength).Clear();
        queuedFrames += frames;
    }

    public int Read(byte[] destination, int offset, int count)
    {
        var bytes = destination.AsSpan(offset, count);
        var alignedLength = count - count % WaveFormat.BlockAlign;
        var frames = MemoryMarshal.Cast<byte, TheaterStereoFrame>(bytes[..alignedLength]);
        bytes[alignedLength..].Clear();

        lock (gate)
        {
            if (!primed && queuedFrames >= delayFrames + StartupFrames) primed = true;
            var quiet = primed ? Math.Min(pauseFrames, frames.Length) : frames.Length;
            pauseFrames -= Math.Min(quiet, pauseFrames);
            var available = CopyWithFades(frames, quiet);
            if (available < frames.Length - quiet)
            {
                primed = false;
                readPhase = 0; historyFrames = 0;
                clockRecovery.Reset();
                underflows++;
            }
            else if (quiet == 0) clockRecovery.Observe(queuedFrames, frames.Length);
            else clockRecovery.RestartWindow();
        }

        return count;
    }

    private int CopyWithFades(Span<TheaterStereoFrame> destination, int quiet)
    {
        var available = 0;
        var readRate = clockRecovery.ReadRate;
        for (var index = 0; index < destination.Length; index++)
        {
            var readAudio = index >= quiet && queuedFrames > 0;
            if (readAudio)
            {
                available++;
                while (spliceSamples.TryPeek(out var sample) && sample <= headSample)
                {
                    spliceSamples.Dequeue();
                    splice = true;
                }
            }
            if (readAudio != wasReadingAudio || (readAudio && splice))
            {
                fadeFrom = lastFrame;
                fadeFramesRemaining = FadeFrames;
                if (readAudio) splice = false;
                wasReadingAudio = readAudio;
            }

            var frame = readAudio ? ReadFrame(readRate) : default;
            if (fadeFramesRemaining > 0)
            {
                var remaining = --fadeFramesRemaining / (float)FadeFrames;
                frame = new(frame.Left + (fadeFrom.Left - frame.Left) * remaining,
                    frame.Right + (fadeFrom.Right - frame.Right) * remaining);
            }

            lastFrame = frame;
            destination[index] = new(frame.Left * volume, frame.Right * volume);
        }
        return available;
    }

    private TheaterStereoFrame ReadFrame(double readRate)
    {
        var frame = ring[head];
        if (readPhase > 0 && queuedFrames > 1)
        {
            // Precomputed windowed-sinc interpolation keeps high frequencies
            // intact during slow clock correction. Both channels share phase.
            var weights = (int)(readPhase * InterpolationPhases) * InterpolationTaps;
            double left = 0, right = 0;
            for (var tap = 0; tap < InterpolationTaps; tap++)
            {
                var relative = Math.Clamp(tap - InterpolationHistory, -historyFrames, queuedFrames - 1);
                var source = ring[(head + relative + ring.Length) % ring.Length];
                var weight = InterpolationWeights[weights + tap];
                left += source.Left * weight; right += source.Right * weight;
            }
            frame = new((float)left, (float)right);
        }
        readPhase += readRate;
        var advance = Math.Min((int)readPhase, queuedFrames);
        readPhase -= advance;
        head = (head + advance) % ring.Length;
        headSample += advance;
        queuedFrames -= advance;
        historyFrames = Math.Min(InterpolationHistory, historyFrames + advance);
        return frame;
    }

    private void Trim(int count, bool resetClock = true)
    {
        var removed = Math.Clamp(count, 0, queuedFrames);
        if (removed == 0) return;
        head = (head + removed) % ring.Length;
        headSample += removed;
        queuedFrames -= removed;
        while (spliceSamples.TryPeek(out var sample) && sample < headSample) spliceSamples.Dequeue();
        splice = true;
        readPhase = 0; historyFrames = 0;
        if (resetClock) clockRecovery.Reset();
    }

    private static float[] MakeInterpolationWeights()
    {
        var result = new float[InterpolationPhases * InterpolationTaps];
        for (var phase = 0; phase < InterpolationPhases; phase++)
        {
            var fraction = phase / (double)InterpolationPhases;
            var sum = 0d;
            for (var tap = 0; tap < InterpolationTaps; tap++)
            {
                var distance = tap - InterpolationHistory - fraction;
                var weight = Sinc(distance) * Sinc(distance / (InterpolationTaps / 2));
                result[phase * InterpolationTaps + tap] = (float)weight; sum += weight;
            }
            for (var tap = 0; tap < InterpolationTaps; tap++) result[phase * InterpolationTaps + tap] /= (float)sum;
        }
        return result;

        static double Sinc(double value) => Math.Abs(value) < 1e-12 ? 1 : Math.Sin(Math.PI * value) / (Math.PI * value);
    }

    private static int ToDelayFrames(int ms) => Math.Clamp(ms, 0, MaximumDelayMilliseconds) * FramesPerMillisecond;
}
