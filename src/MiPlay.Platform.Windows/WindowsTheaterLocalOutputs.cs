using MiPlay.Core.Audio;

namespace MiPlay.Platform.Windows;

/// <summary>A single local sink, replaceable in tests without opening a Windows audio device.</summary>
public interface IWindowsTheaterLocalOutput : IDisposable
{
    void Push(TheaterAudioBlock block);
    void SetDelay(int milliseconds);
    void SetVolume(int percent);
    WindowsTheaterEndpointSyncDiagnostics? SyncDiagnostics => null;
}

public sealed record WindowsTheaterLocalOutputSettings(string EndpointId, TheaterStereoMix Mix,
    int DelayMilliseconds, int Volume, string? CaptureEndpointId = null);

/// <summary>
/// Fans one capture timeline out to independently buffered physical Windows endpoints.
/// Changes and render failures affect only the selected endpoint, never another output.
/// </summary>
public sealed class WindowsTheaterLocalOutputs : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> outputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<WindowsTheaterLocalOutputSettings, IWindowsTheaterLocalOutput> factory;
    private bool disposed;

    public WindowsTheaterLocalOutputs(Func<WindowsTheaterLocalOutputSettings, IWindowsTheaterLocalOutput>? factory = null)
    {
        this.factory = factory ?? (settings => new WindowsTheaterLocalOutput(settings.EndpointId, settings.Mix,
            settings.DelayMilliseconds, settings.Volume, settings.CaptureEndpointId));
    }

    /// <summary>Raised after a failed endpoint has been removed. A retry requires SetOutput.</summary>
    public event Action<string, Exception>? OutputFailed;

    public IReadOnlyList<string> ActiveEndpointIds
    {
        get { lock (gate) return outputs.Keys.ToArray(); }
    }

    public IReadOnlyList<string> Keys => ActiveEndpointIds;

    public bool Contains(string endpointId)
    {
        lock (gate) return outputs.ContainsKey(endpointId);
    }

    public WindowsTheaterEndpointSyncDiagnostics? GetSyncDiagnostics(string endpointId)
    {
        lock (gate) return outputs.GetValueOrDefault(endpointId)?.Sink.SyncDiagnostics;
    }

    public void AddOrUpdate(string endpointId, TheaterStereoMix mix, int delayMilliseconds, int volume,
        string? captureEndpointId = null) => SetOutput(new(endpointId, mix, delayMilliseconds, volume, captureEndpointId));

    /// <summary>
    /// Opens lazily on the next PCM block. Volume and delay preserve an existing sink's queued audio;
    /// a changed channel mix or capture endpoint replaces only that sink.
    /// </summary>
    public void SetOutput(WindowsTheaterLocalOutputSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.EndpointId);
        ArgumentNullException.ThrowIfNull(settings.Mix);
        ArgumentNullException.ThrowIfNull(settings.Mix.Left);
        ArgumentNullException.ThrowIfNull(settings.Mix.Right);
        if (StringComparer.OrdinalIgnoreCase.Equals(settings.EndpointId, settings.CaptureEndpointId))
            throw new InvalidOperationException("本地播放和采集不能使用同一个端点。");

        // Own the channel lists so later UI edits cannot mutate a running route.
        settings = settings with
        {
            Mix = settings.Mix with { Left = settings.Mix.Left.ToArray(), Right = settings.Mix.Right.ToArray() },
            DelayMilliseconds = Math.Clamp(settings.DelayMilliseconds, 0, 2_000),
            Volume = Math.Clamp(settings.Volume, 0, 100),
        };

        Entry? previous = null;
        Exception? controlFailure = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (outputs.TryGetValue(settings.EndpointId, out previous) && SameRoute(previous.Settings, settings))
            {
                // These controls operate on the existing buffer and do not reopen WASAPI.
                try
                {
                    previous.Sink.SetDelay(settings.DelayMilliseconds);
                    previous.Sink.SetVolume(settings.Volume);
                    outputs[settings.EndpointId] = previous with { Settings = settings };
                    return;
                }
                catch (Exception error)
                {
                    outputs.Remove(settings.EndpointId);
                    controlFailure = error;
                }
            }
            else
            {
                // If creation fails, retain the old sink rather than losing a working output.
                var candidate = factory(settings) ?? throw new InvalidOperationException("本地播放设备未能创建。");
                outputs[settings.EndpointId] = new(settings, candidate);
            }
        }
        DisposeSink(previous?.Sink);
        if (controlFailure is not null)
        {
            NotifyFailure(settings.EndpointId, controlFailure);
            throw new InvalidOperationException("本地播放设备已停止，请重新选择设备后再试。", controlFailure);
        }
    }

    public bool Remove(string endpointId)
    {
        Entry? removed;
        lock (gate) outputs.Remove(endpointId, out removed);
        DisposeSink(removed?.Sink);
        return removed is not null;
    }

    public bool SetDelay(string endpointId, int milliseconds) => UpdateControl(endpointId, Math.Clamp(milliseconds, 0, 2_000), true);

    public bool SetVolume(string endpointId, int percent) => UpdateControl(endpointId, Math.Clamp(percent, 0, 100), false);

    private bool UpdateControl(string endpointId, int value, bool delay)
    {
        Entry? failed = null;
        Exception? failure = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!outputs.TryGetValue(endpointId, out var entry)) return false;
            try
            {
                if (delay) entry.Sink.SetDelay(value);
                else entry.Sink.SetVolume(value);
                outputs[endpointId] = entry with
                {
                    Settings = delay ? entry.Settings with { DelayMilliseconds = value } : entry.Settings with { Volume = value },
                };
            }
            catch (Exception error)
            {
                outputs.Remove(endpointId);
                failed = entry;
                failure = error;
            }
        }
        if (failed is null) return true;
        DisposeSink(failed.Sink);
        NotifyFailure(failed.Settings.EndpointId, failure!);
        return false;
    }

    public void Push(TheaterAudioBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (block.Channels.Count == 0 || block.InterleavedSamples.Length % block.Channels.Count != 0)
            throw new ArgumentException("本地监听收到无效的 PCM 声道数据。", nameof(block));

        List<(Entry Entry, Exception Error)>? failed = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var entry in outputs.Values)
            {
                try { entry.Sink.Push(block); }
                catch (Exception error) { (failed ??= []).Add((entry, error)); }
            }
            if (failed is not null)
                foreach (var (entry, _) in failed) outputs.Remove(entry.Settings.EndpointId);
        }

        if (failed is null) return;
        foreach (var (entry, error) in failed)
        {
            DisposeSink(entry.Sink);
            NotifyFailure(entry.Settings.EndpointId, error);
        }
    }

    private void NotifyFailure(string endpointId, Exception error)
    {
        if (OutputFailed is not { } handlers) return;
        foreach (Action<string, Exception> handler in handlers.GetInvocationList())
        {
            // UI or diagnostic observers must not terminate capture for the remaining devices.
            try { handler(endpointId, error); }
            catch { }
        }
    }

    private static bool SameRoute(WindowsTheaterLocalOutputSettings first, WindowsTheaterLocalOutputSettings second) =>
        StringComparer.OrdinalIgnoreCase.Equals(first.CaptureEndpointId, second.CaptureEndpointId)
        && first.Mix.IsDownmix == second.Mix.IsDownmix
        && first.Mix.DownmixSide == second.Mix.DownmixSide
        && first.Mix.Left.SequenceEqual(second.Mix.Left) && first.Mix.Right.SequenceEqual(second.Mix.Right);

    private static void DisposeSink(IWindowsTheaterLocalOutput? sink)
    {
        // Teardown of an unplugged WASAPI endpoint can itself fail. Still retire the other sinks.
        try { sink?.Dispose(); }
        catch { }
    }

    public void Dispose()
    {
        Entry[] retired;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            retired = outputs.Values.ToArray();
            outputs.Clear();
        }
        foreach (var entry in retired) DisposeSink(entry.Sink);
    }

    private sealed record Entry(WindowsTheaterLocalOutputSettings Settings, IWindowsTheaterLocalOutput Sink);
}
