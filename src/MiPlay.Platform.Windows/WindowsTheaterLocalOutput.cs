using System.Diagnostics;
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
    private readonly object clockReadGate = new();
    private readonly string endpointId;
    private readonly string? captureEndpointId;
    private readonly TheaterStereoMix mix;
    private readonly TheaterStereoDelay buffer;
    private readonly Func<WindowsTheaterSyncAnchor?>? syncReference;
    private WindowsTheaterEndpointSyncDiagnostics? syncDiagnostics;
    private TheaterStereoMixer? mixer;
    private IReadOnlyList<TheaterChannel>? mixerLayout;
    private TheaterStereoFrame[] mixedFrames = [];
    private MMDevice? device;
    private WasapiOut? output;
    private Timer? clockPoll;
    private Exception? outputFailure;
    private bool disposed;

    public WindowsTheaterLocalOutput(string endpointId, TheaterStereoMix mix, int delayMilliseconds, int volume,
        string? captureEndpointId = null, Func<WindowsTheaterSyncAnchor?>? syncReference = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        ArgumentNullException.ThrowIfNull(mix);
        if (StringComparer.OrdinalIgnoreCase.Equals(endpointId, captureEndpointId))
            throw new InvalidOperationException("本地播放和采集不能使用同一个端点。");

        this.endpointId = endpointId;
        this.captureEndpointId = captureEndpointId;
        this.mix = mix;
        this.syncReference = syncReference;
        buffer = new(delayMilliseconds, volume, trackHardwareClock: syncReference is not null);
    }

    public WindowsTheaterEndpointSyncDiagnostics? SyncDiagnostics => Volatile.Read(ref syncDiagnostics);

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
                mixer!.Mix(block, skippedFrames + frame, out var left, out var right);
                mixedFrames[frame] = new(left, right);
            }

            buffer.Push(mixedFrames.AsSpan(0, usableFrames), block.FirstSample + skippedFrames,
                block.Discontinuity, resetTimeline: layoutChanged || skippedFrames != 0);
            if (output is null) StartPlayback();
        }
    }

    private void ObserveHardwareClock(WasapiOut player)
    {
        // Driver calls are independent of capture, rendering and the UI. Skip a timer tick if
        // the previous read is unfinished, and serialize with the lifetime of the WASAPI stream.
        if (!Monitor.TryEnter(clockReadGate)) return;
        try
        {
            if (Volatile.Read(ref disposed)) return;
            var outputFrame = double.NaN;
            var measured = Stopwatch.GetTimestamp();
            WindowsTheaterSyncAnchor? reference = null;
            try
            {
                reference = syncReference!.Invoke();
                if (reference is { } anchor && measured - anchor.PublishedTicks <= Stopwatch.Frequency / 2)
                {
                    // Use the stream that received IWaveProvider.Read, not a second AudioClient.
                    // Shared-mode WasapiOut requests the provider's 48 kHz format even when sysmix differs.
                    var beforeQuery = Stopwatch.GetTimestamp();
                    var bytes = player.GetPosition();
                    var afterQuery = Stopwatch.GetTimestamp();
                    measured = beforeQuery + (afterQuery - beforeQuery) / 2;
                    if (bytes > 0 && afterQuery - beforeQuery <= Stopwatch.Frequency / 100 &&
                        player.OutputWaveFormat.SampleRate == buffer.WaveFormat.SampleRate)
                        outputFrame = bytes / (double)player.OutputWaveFormat.BlockAlign;
                }
            }
            catch (Exception)
            {
                // Clock discovery is optional. Driver HRESULTs can also map to managed exceptions.
                // Never let a failed probe terminate playback from this timer thread.
            }
            Volatile.Write(ref syncDiagnostics, buffer.ObserveHardwarePosition(outputFrame, measured, reference));
        }
        finally { Monitor.Exit(clockReadGate); }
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
            if (syncReference is not null)
                clockPoll = new(state => ObserveHardwareClock((WasapiOut)state!), player, 250, 250);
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
        Timer? poll;
        lock (gate)
        {
            if (disposed) return;
            Volatile.Write(ref disposed, true);
            player = output;
            activeDevice = device;
            poll = clockPoll;
            clockPoll = null;
            output = null;
            device = null;
        }
        poll?.Dispose();

        try
        {
            if (player is not null)
            {
                lock (clockReadGate)
                {
                    player.PlaybackStopped -= OnPlaybackStopped;
                    player.Dispose();
                }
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
    private const int MinimumRealignmentFrames = 60 * FramesPerMillisecond;
    private const int MaximumRealignmentFrames = 400 * FramesPerMillisecond;
    private const int MaximumSameEpochRealignmentFrames = 100 * FramesPerMillisecond;
    private const int RealignmentReserveFrames = 60 * FramesPerMillisecond;
    private const int RealignmentWindowFrames = 3 * TheaterAudioBlock.SampleRate;
    private const int QuietSearchFrames = TheaterAudioBlock.SampleRate * 3 / 2;
    private const float QuietPeak = .00316f; // About -50 dBFS before the endpoint volume control.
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
    private long configuredDelayRevision;
    private long? lastConfiguredDelayChangeTicks;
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
    private int reprimes;
    private bool reprimePending;
    private readonly TheaterLocalRenderPositions? renderPositions;
    private readonly TheaterLocalSyncFollower? syncFollower;
    private double? referencePhase;
    private long referenceWrittenFrames;
    private long realignmentDeadlineFrame;
    private bool sameEpochRealignment;
    private double pendingPhase;
    private bool quietOnly;
    private long? lastTrack;
    private long trackOpportunityUntil;
    private bool lastRealignmentInQuietAudio;
    private long realignmentFirstAudioFrame;
    private int realignmentHoldFrames;
    private int coarseRealignments;
    private int lastRealignmentFrames;

    public TheaterStereoDelay(int delayMilliseconds, int volume, bool trackHardwareClock = false)
    {
        delayFrames = ToDelayFrames(delayMilliseconds);
        this.volume = Math.Clamp(volume, 0, 100) / 100f;
        if (trackHardwareClock)
        {
            renderPositions = new();
            syncFollower = new();
        }
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(TheaterAudioBlock.SampleRate, 2);
    internal int BufferedFrames { get { lock (gate) return queuedFrames; } }
    internal double ClockCorrectionPpm { get { lock (gate) return clockRecovery.CorrectionPpm; } }
    internal long SafetyDiscardedFrames { get { lock (gate) return safetyDiscardedFrames; } }
    internal int Underflows { get { lock (gate) return underflows; } }

    internal WindowsTheaterEndpointSyncDiagnostics ObserveHardwarePosition(double outputFrame, long stopwatchTicks,
        WindowsTheaterSyncAnchor? anchor)
    {
        lock (gate)
        {
            var previousEpoch = syncFollower?.ReferenceEpoch;
            var hadBaseline = syncFollower?.HasBaseline == true;
            var played = outputFrame >= realignmentFirstAudioFrame ? renderPositions?.SourceSampleAt(outputFrame) : null;
            referencePhase = syncFollower?.Observe(played, stopwatchTicks, anchor);
            referenceWrittenFrames = renderPositions?.WrittenFrames ?? 0;
            if (anchor is { } currentAnchor)
            {
                if (hadBaseline && lastTrack is { } prior && currentAnchor.TrackGeneration > prior)
                    trackOpportunityUntil = referenceWrittenFrames + RealignmentWindowFrames;
                lastTrack = currentAnchor.TrackGeneration;
            }
            // A quiet opportunity can be deferred across multiple render calls. Revoke
            // it if the observed offset changes or the clock becomes unavailable.
            if (sameEpochRealignment && (referencePhase is not { } currentPhase ||
                Math.Abs(currentPhase - pendingPhase) > 8 * FramesPerMillisecond))
            {
                realignmentDeadlineFrame = 0;
                sameEpochRealignment = false;
            }
            if (previousEpoch is { } previous && syncFollower?.ReferenceEpoch is { } current && previous != current)
            {
                trackOpportunityUntil = 0;
                sameEpochRealignment = false;
                realignmentDeadlineFrame = hadBaseline && current > previous ? referenceWrittenFrames + RealignmentWindowFrames : 0;
            }
            else if (syncFollower?.StablePhaseFrames is { } phase && referencePhase.HasValue &&
                (syncFollower.ConfirmedPhaseStep || (referenceWrittenFrames < trackOpportunityUntil &&
                    Math.Abs(phase) >= TheaterLocalSyncFollower.TrackOpportunityFrames)))
            {
                if (syncFollower.ConfirmedPhaseStep) clockRecovery.RetireOpposingCorrection(phase);
                if (referenceWrittenFrames >= realignmentDeadlineFrame ||
                    (sameEpochRealignment && quietOnly && syncFollower.ConfirmedPhaseStep))
                {
                    sameEpochRealignment = true;
                    pendingPhase = phase;
                    quietOnly = !syncFollower.ConfirmedPhaseStep;
                    realignmentDeadlineFrame = quietOnly ? trackOpportunityUntil : referenceWrittenFrames + RealignmentWindowFrames;
                }
            }
            if (referencePhase is null) clockRecovery.LoseReference();
            return new(stopwatchTicks, played, clockRecovery.FollowingReference, syncFollower?.ReferenceEpoch,
                referencePhase / FramesPerMillisecond, clockRecovery.CorrectionPpm, queuedFrames, underflows,
                reprimes, safetyDiscardedFrames, coarseRealignments, lastRealignmentFrames)
            {
                ConfiguredDelayMilliseconds = delayFrames / FramesPerMillisecond,
                ConfiguredDelayRevision = configuredDelayRevision,
                LastConfiguredDelayChangeTicks = lastConfiguredDelayChangeTicks,
                LastRealignmentInQuietAudio = lastRealignmentInQuietAudio,
            };
        }
    }

    public void SetDelay(int milliseconds)
    {
        lock (gate)
        {
            var target = ToDelayFrames(milliseconds);
            var difference = target - delayFrames;
            delayFrames = target;
            if (difference == 0) return;
            configuredDelayRevision++;
            lastConfiguredDelayChangeTicks = Stopwatch.GetTimestamp();
            clockRecovery.ChangeDelay(difference);
            InvalidateSyncReference(discardBaseline: true);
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
                ResetTimeline(firstSample, discardSyncBaseline: nextSample is null || sampleGap < 0);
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
                InvalidateSyncReference();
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

    private void ResetTimeline(long firstSample, bool discardSyncBaseline)
    {
        queuedFrames = head = pauseFrames = 0;
        headSample = firstSample;
        reprimePending |= primed;
        primed = false;
        splice = true;
        spliceSamples.Clear();
        readPhase = 0;
        historyFrames = 0;
        clockRecovery.Reset();
        InvalidateSyncReference(discardSyncBaseline);
    }

    private void InvalidateSyncReference(bool discardBaseline = false)
    {
        renderPositions?.Invalidate();
        realignmentFirstAudioFrame = 0;
        realignmentHoldFrames = 0;
        if (discardBaseline || sameEpochRealignment)
        {
            realignmentDeadlineFrame = 0;
            sameEpochRealignment = false;
        }
        if (discardBaseline)
        {
            trackOpportunityUntil = 0;
            syncFollower?.Reset();
        }
        else syncFollower?.Suspend();
        referencePhase = null;
        clockRecovery.LoseReference();
    }

    private double? FreshReferencePhase => renderPositions is not null && renderPositions.WrittenFrames - referenceWrittenFrames <=
        TheaterAudioBlock.SampleRate / 2 ? referencePhase : null;

    private void TryRealignToReference(int renderFrames)
    {
        var minimum = !sameEpochRealignment ? MinimumRealignmentFrames :
            quietOnly ? TheaterLocalSyncFollower.TrackOpportunityFrames : TheaterLocalSyncFollower.PhaseStepFrames;
        if (renderPositions is null || !primed || pauseFrames != 0 || realignmentHoldFrames != 0 ||
            renderPositions.WrittenFrames >= realignmentDeadlineFrame || FreshReferencePhase is not { } phase ||
            Math.Abs(phase) < minimum) return;

        var reserve = Math.Max(RealignmentReserveFrames, renderFrames + 2);
        // Positive phase means our hardware is behind. Negative phase means listening to silence
        // while retaining the queued source closes the gap without changing the saved delay.
        var available = phase > 0 ? queuedFrames - reserve : delayFrames + HeadroomFrames - queuedFrames - reserve;
        var maximum = sameEpochRealignment ? MaximumSameEpochRealignmentFrames : MaximumRealignmentFrames;
        var adjustment = (int)Math.Round(Math.Min(Math.Abs(phase), Math.Min(available, maximum)));
        if (adjustment < minimum) return;

        // In an inter-track gap check the entire region that would be removed, including
        // both sides of the splice. A track change on its own never cuts audible PCM.
        var quiet = IsQuietSplice(phase > 0 ? adjustment : 0);
        if (sameEpochRealignment && !quiet &&
            (quietOnly || (Math.Abs(phase) <= MaximumSameEpochRealignmentFrames &&
                renderPositions.WrittenFrames < realignmentDeadlineFrame - RealignmentWindowFrames + QuietSearchFrames)))
            return;

        lastRealignmentInQuietAudio = quiet;
        trackOpportunityUntil = 0;
        realignmentDeadlineFrame = 0;
        InvalidateSyncReference();
        if (phase > 0) Trim(adjustment, resetClock: false);
        else realignmentHoldFrames = adjustment;
        // Source passed to WASAPI before the adjustment may still be in the hardware buffer.
        // Reacquire the same calibrated offset only once the new PCM reaches the cursor.
        realignmentFirstAudioFrame = renderPositions.WrittenFrames + realignmentHoldFrames;
        clockRecovery.RetireOpposingCorrection(phase);
        clockRecovery.RecenterBuffer();
        coarseRealignments++;
        lastRealignmentFrames = phase > 0 ? adjustment : -adjustment;
    }

    private bool IsQuietSplice(int skippedFrames)
    {
        if (queuedFrames < skippedFrames + FadeFrames || !Quiet(lastFrame)) return false;
        for (var i = 0; i < skippedFrames + FadeFrames; i++)
            if (!Quiet(ring[(head + i) % ring.Length])) return false;
        return true;

        static bool Quiet(TheaterStereoFrame frame) =>
            Math.Abs(frame.Left) <= QuietPeak && Math.Abs(frame.Right) <= QuietPeak;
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
            if (!primed && queuedFrames >= delayFrames + StartupFrames)
            {
                primed = true;
                if (reprimePending) reprimes++;
                reprimePending = false;
            }
            TryRealignToReference(frames.Length);
            var quiet = primed ? Math.Min(pauseFrames + realignmentHoldFrames, frames.Length) : frames.Length;
            var manualQuiet = Math.Min(quiet, pauseFrames);
            pauseFrames -= manualQuiet;
            realignmentHoldFrames -= Math.Min(quiet - manualQuiet, realignmentHoldFrames);
            var firstSourceSample = headSample + readPhase;
            var readRate = clockRecovery.ReadRate;
            var available = CopyWithFades(frames, quiet);
            renderPositions?.Append(frames.Length, quiet, available, firstSourceSample, readRate);
            if (available < frames.Length - quiet)
            {
                primed = false;
                reprimePending = true;
                readPhase = 0; historyFrames = 0;
                clockRecovery.Reset();
                InvalidateSyncReference();
                underflows++;
            }
            else if (quiet == 0)
            {
                clockRecovery.Observe(queuedFrames, frames.Length, FreshReferencePhase);
            }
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
