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
                layoutChanged || block.Discontinuity || skippedFrames != 0);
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
    internal const int CapacityFrames = MaximumDelayMilliseconds * FramesPerMillisecond + HeadroomFrames;

    private readonly object gate = new();
    private readonly TheaterStereoFrame[] ring = new TheaterStereoFrame[CapacityFrames];
    private int delayFrames;
    private int queuedFrames;
    private int head;
    private int pauseFrames;
    private float volume;
    private bool primed;
    private long? nextSample;
    private bool splice;
    private bool wasReadingAudio;
    private int fadeFramesRemaining;
    private TheaterStereoFrame fadeFrom;
    private TheaterStereoFrame lastFrame;

    public TheaterStereoDelay(int delayMilliseconds, int volume)
    {
        delayFrames = ToDelayFrames(delayMilliseconds);
        this.volume = Math.Clamp(volume, 0, 100) / 100f;
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(TheaterAudioBlock.SampleRate, 2);

    public void SetDelay(int milliseconds)
    {
        lock (gate)
        {
            var target = ToDelayFrames(milliseconds);
            var difference = target - delayFrames;
            delayFrames = target;
            if (!primed || difference == 0) return;

            if (difference > 0)
            {
                pauseFrames += difference;
            }
            else
            {
                var reduction = -difference;
                var canceledPause = Math.Min(pauseFrames, reduction);
                pauseFrames -= canceledPause;
                Trim(reduction - canceledPause);
            }
        }
    }

    public void SetVolume(int percent)
    {
        lock (gate) volume = Math.Clamp(percent, 0, 100) / 100f;
    }

    public void Push(ReadOnlySpan<TheaterStereoFrame> frames, long firstSample, bool discontinuity)
    {
        lock (gate)
        {
            if (discontinuity || (nextSample is { } expected && firstSample != expected))
            {
                queuedFrames = head = pauseFrames = 0;
                primed = false;
                splice = true;
            }

            nextSample = firstSample + frames.Length;
            // A slow render device cannot accumulate an ever-growing offset.
            var queueLimit = delayFrames + HeadroomFrames;
            if (frames.Length > queueLimit)
            {
                Trim(queuedFrames);
                frames = frames[^queueLimit..];
            }
            Trim(queuedFrames + frames.Length - queueLimit);

            var tail = (head + queuedFrames) % ring.Length;
            var firstLength = Math.Min(frames.Length, ring.Length - tail);
            frames[..firstLength].CopyTo(ring.AsSpan(tail));
            frames[firstLength..].CopyTo(ring);
            queuedFrames += frames.Length;
        }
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
            var available = Math.Min(frames.Length - quiet, queuedFrames);
            CopyWithFades(frames, quiet, available);
            if (available < frames.Length - quiet) primed = false;
        }

        return count;
    }

    private void CopyWithFades(Span<TheaterStereoFrame> destination, int quiet, int available)
    {
        for (var index = 0; index < destination.Length; index++)
        {
            var readAudio = index >= quiet && index < quiet + available;
            if (readAudio != wasReadingAudio || (readAudio && splice))
            {
                fadeFrom = lastFrame;
                fadeFramesRemaining = FadeFrames;
                if (readAudio) splice = false;
                wasReadingAudio = readAudio;
            }

            var frame = readAudio ? ReadFrame() : default;
            if (fadeFramesRemaining > 0)
            {
                var remaining = --fadeFramesRemaining / (float)FadeFrames;
                frame = new(frame.Left + (fadeFrom.Left - frame.Left) * remaining,
                    frame.Right + (fadeFrom.Right - frame.Right) * remaining);
            }

            lastFrame = frame;
            destination[index] = new(frame.Left * volume, frame.Right * volume);
        }
    }

    private TheaterStereoFrame ReadFrame()
    {
        var frame = ring[head];
        head = (head + 1) % ring.Length;
        queuedFrames--;
        return frame;
    }

    private void Trim(int count)
    {
        var removed = Math.Clamp(count, 0, queuedFrames);
        if (removed == 0) return;
        head = (head + removed) % ring.Length;
        queuedFrames -= removed;
        splice = true;
    }

    private static int ToDelayFrames(int ms) => Math.Clamp(ms, 0, MaximumDelayMilliseconds) * FramesPerMillisecond;
}
