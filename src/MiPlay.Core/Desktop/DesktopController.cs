using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Audio;
using MiPlay.Desktop.Services.Dlna;

namespace MiPlay.Desktop.Services;

public sealed record SpeakerCard(string Id, string Name, string Model, bool Online, bool Selected,
    string State, string Message, int? Volume, int DelayMilliseconds,
    string GroupId = "", string GroupName = "", string Channel = "", string Failure = "None",
    string Transport = "MiPlay", string ChannelRoute = "Stereo", DesktopDiagnostic? Diagnostics = null, bool IsLocalReceiver = false);
public sealed record DesktopSnapshot(IReadOnlyList<SpeakerCard> Speakers, bool Scanning,
    string DiscoveryMessage, bool MuteLocalOutput, bool SupportsLocalMute, long Revision = 0,
    bool SynchronizedPlayback = true, int AudioBitRate = MiPlayProtocolConstants.AacBitRate,
    DesktopAudioSource? AudioSource = null, IReadOnlyList<AudioSourceItem>? OutputDevices = null,
    IReadOnlyList<AudioSourceItem>? CandidateProcesses = null, bool DlnaEnabled = false,
    IReadOnlyList<AudioSourceItem>? InputDevices = null,
    int? MasterVolume = null, bool CanAdjustMasterVolume = false,
    bool CanControlPlayback = false, bool PlaybackPaused = false, bool PlaybackControlBusy = false,
    DesktopLoudnessOptions? Loudness = null, DesktopLoudnessStatus? LoudnessStatus = null,
    IReadOnlyList<DesktopLocalOutput>? LocalOutputs = null, string? LocalPlaybackStatus = null,
    IReadOnlyList<string>? SelectedLocalOutputIds = null, IReadOnlyList<string>? ActiveLocalOutputIds = null,
    bool LocalFollowsNetworkClock = false);

/// <summary>UI-independent multi-speaker commands, persistence and continuous discovery.</summary>
public sealed partial class DesktopController : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly SharedDesktopAudioPlatform platform;
    private readonly ISpeakerDiscovery discovery;
    private readonly DesktopStore store;
    private readonly DesktopCastGroup group;
    private readonly MiPlayMediaState mediaState = new();
    private readonly DesktopTrackLoudness? loudness;
    private readonly IDesktopLocalPlayback? localPlayback;
    public void UpdateMedia(MiPlayMediaSnapshot? media) => mediaState.Update(media);
    private readonly Func<ICastSession>? sessionFactory;
    private readonly Func<string>? encoderPath;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> topologyStops = [];
    private readonly List<Task> recoveryTasks = [];
    private readonly SemaphoreSlim configurationGate = new(1, 1);
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private readonly SemaphoreSlim audioSourcesGate = new(1, 1);
    private IReadOnlyList<AudioSourceItem> outputDevices = [], candidateProcesses = [], inputDevices = [];
    private readonly SemaphoreSlim groupVolumeGate = new(1, 1);
    private readonly SemaphoreSlim masterVolumeGate = new(1, 1);
    private readonly SemaphoreSlim playbackControlGate = new(1, 1);
    private readonly Dictionary<string, double> mutedBalance = new(StringComparer.OrdinalIgnoreCase);
    private long masterVolumeRevision;
    private bool playbackControlBusy;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TimeSpan scanInterval, offlineAfter;
    private readonly TimeSpan? retryDelay;
    private readonly Func<DateTimeOffset> now;
    private DesktopSettings settings;
    private Task? discoveryTask;
    private bool scanning, disposed, modeChanging;
    private long revision;
    private string discoveryMessage = "正在查找附近音箱…";
    public event EventHandler<DesktopSnapshot>? Changed;

    public DesktopController(IDesktopAudioPlatform platform, ISpeakerDiscovery discovery, DesktopStore store,
        Func<ICastSession>? sessionFactory = null, Func<string>? encoderPath = null,
        TimeSpan? scanInterval = null, TimeSpan? offlineAfter = null, Func<DateTimeOffset>? now = null,
        TimeSpan? retryDelay = null, bool supportsTrackLoudness = false, IDesktopLocalPlayback? localPlayback = null)
    {
        this.localPlayback = localPlayback;
        this.platform = new(platform); this.discovery = discovery; this.store = store;
        if (discovery is SpeakerDiscovery networkDiscovery)
            networkDiscovery.CanReadIdentity = id => { lock (sync) return !entries.TryGetValue(id, out var e) ||
                !e.Wanted || e.Status.State == DesktopCastState.WaitingForDevice; };
        group = new(this.platform, prepareChannelRoutes: () => { lock (sync) return settings?.Speakers?.Values.Any(p => p.ChannelRoute != "Stereo" && string.IsNullOrEmpty(p.GroupId)) == true; }, localPlayback: localPlayback);
        this.sessionFactory = sessionFactory;
        this.encoderPath = encoderPath;
        this.scanInterval = scanInterval ?? TimeSpan.FromSeconds(2);
        this.offlineAfter = offlineAfter ?? TimeSpan.FromSeconds(18);
        this.retryDelay = retryDelay;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        settings = store.Load();
        if (!MiPlayAudioQuality.IsSupported(settings.AudioBitRate)) settings = settings with { AudioBitRate = 256_000 };
        settings = settings with { Speakers = settings.Speakers ?? new(), MuteLocalOutput = settings.MuteLocalOutput && platform.SupportsLocalMute && settings.AudioSource?.Mode != "input",
            AudioSource = settings.AudioSource is { Mode: "system" or "input" } saved ? saved : new() };
        if (supportsTrackLoudness)
            loudness = new(Path.Combine(store.DirectoryPath, "track-loudness.json"), settings.Loudness ?? new());
        settings = settings with { LocalOutputs = NormalizeLocalOutputs(settings.LocalOutputs ?? []) };
        localPlayback?.Configure([]);
        if (loudness is not null || localPlayback is not null)
        {
            this.platform.ProcessCapturedFrame = (frame, selection) =>
            {
                if (loudness?.Enabled == true) loudness.Process(frame, mediaState.Read(), selection switch
                {
                    CaptureSelection.Process process => "process:" + process.DisplayName,
                    CaptureSelection.SystemMix system => "system:" + system.EndpointId,
                    CaptureSelection.InputDevice input => "input:" + input.EndpointId,
                    _ => "",
                });
                localPlayback?.Write(frame, selection);
            };
            this.platform.CaptureReleased = () =>
            {
                localPlayback?.EndCapture();
                return loudness?.EndCapture() ?? Task.CompletedTask;
            };
        }
        if (discovery is SpeakerDiscovery allDiscovery) allDiscovery.DlnaEnabled = settings.DlnaEnabled;
        foreach (var (id, value) in settings.Speakers)
        {
            var preferences = value with { Volume = value.Volume is { } v ? Math.Clamp(v, 0, 100) : null,
                DelayMilliseconds = Math.Clamp(value.DelayMilliseconds, 0, 2000),
                ChannelRoute = Enum.TryParse<AudioChannelRoute>(value.ChannelRoute, out var route) && Enum.IsDefined(route)
                    && string.IsNullOrEmpty(value.GroupId) ? route.ToString() : "Stereo" };
            entries[id] = CreateEntry(id, preferences);
        }
        platform.Suspending += OnSuspending;
        this.platform.SetMutedAsync(settings.MuteLocalOutput).GetAwaiter().GetResult();
    }

    public DesktopSnapshot Snapshot
    {
        get
        {
            lock (sync)
            {
                var volumeTargets = GetVolumeTargetsLocked();
                var playbackTargets = GetPlaybackTargetsLocked();
                var hasLocal = localSelected.Count > 0;
                return new(entries.Values.Select(e => new SpeakerCard(e.Id, e.Preferences.Name, e.Preferences.Model,
                    e.Online, e.Wanted, e.Status.State.ToString(), e.Status.Message,
                    IsCasting(e) ? e.Service.ReceiverVolume ?? e.Preferences.Volume : e.Preferences.Volume,
                    e.Preferences.DelayMilliseconds,
                    e.Preferences.GroupId, e.Preferences.GroupName, e.Preferences.Channel, e.Status.Failure.ToString(),
                    e.Speaker?.Transport ?? e.Preferences.Transport, e.Preferences.ChannelRoute, DesktopDiagnostic.From(e.Status.Diagnostics, e.Service.CastDurationSeconds),
                    IsLocalReceiver(e.Speaker))).ToArray(),
                    scanning, discoveryMessage, settings.MuteLocalOutput, platform.SupportsLocalMute && settings.AudioSource?.Mode != "input", ++revision,
                    settings.SynchronizedPlayback, settings.AudioBitRate, settings.AudioSource, outputDevices, candidateProcesses, settings.DlnaEnabled, inputDevices,
                    volumeTargets.Length == 0 ? null : volumeTargets.Max(t => t.Volume), volumeTargets.Length > 0,
                    (playbackTargets.Length > 0 || hasLocal) && !HasStartingMiPlayLocked(),
                    (playbackTargets.Length > 0 || hasLocal) && (!hasLocal || localPaused) &&
                        playbackTargets.All(e => e.Service.ReceiverPaused), playbackControlBusy,
                    loudness is null ? null : (settings.Loudness ?? new DesktopLoudnessOptions()).Validated(), loudness?.Status,
                    localPlayback is null ? null : settings.LocalOutputs, localPlayback?.Status,
                    localPlayback is null ? null : localSelected.ToArray(), localPlayback?.ActiveDeviceIds,
                    localPlayback?.FollowingNetworkClock == true);
            }
        }
    }
    public void StartDiscovery()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            discoveryTask ??= Task.Run(async () =>
            {
                try
                {
                    try { await RefreshAudioSourcesAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (!lifetime.IsCancellationRequested) { store.Log("audio-sources", ex.Message); }
                    while (!lifetime.IsCancellationRequested)
                    {
                        await RefreshAsync().ConfigureAwait(false);
                        await Task.Delay(scanInterval, lifetime.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            });
        }
    }
    public async Task RefreshAsync()
    {
        if (!await scanGate.WaitAsync(0, lifetime.Token).ConfigureAwait(false)) return;
        try
        {
            lock (sync) scanning = true;
            Publish();
            if (localPlayback is not null)
            {
                try { await UpdateOutputDevicesAsync(platform.GetOutputDevices()).ConfigureAwait(false); }
                catch (Exception ex) when (!lifetime.IsCancellationRequested) { store.Log("local-outputs", ex.Message); }
            }
            var found = await discovery.SearchAsync(lifetime.Token).ConfigureAwait(false);
            lock (sync)
            {
                var observedAt = now();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var speaker in found)
                {
                    if (speaker.Transport == "DLNA" && !settings.DlnaEnabled) continue;
                    seen.Add(speaker.Id);
                    if (!entries.TryGetValue(speaker.Id, out var entry))
                        entries[speaker.Id] = entry = CreateEntry(speaker.Id, new(speaker.Name, speaker.Model, Transport: speaker.Transport));
                    entry.Speaker = speaker; entry.LastSeen = observedAt; entry.Online = true;
                    entry.MissingSince = null; entry.AbsenceConfirmed = false;
                    entry.Preferences = entry.Preferences with { Name = speaker.Name, Model = speaker.Model, Transport = speaker.Transport };
                    if (speaker.Identity is { } identity) ApplyIdentity(entry, identity);
                }
                foreach (var entry in entries.Values)
                {
                    if (!seen.Contains(entry.Id))
                    {
                        entry.MissingSince ??= observedAt;
                        if (observedAt - entry.MissingSince >= offlineAfter) entry.AbsenceConfirmed = true;
                        if (entry.Recovery is { } pending && entry.AbsenceConfirmed) pending.SawAbsence = true;
                    }
                    if (observedAt - entry.LastSeen > offlineAfter) entry.Online = IsCasting(entry);
                }
                CancelUnanchoredRecoveriesLocked();
                foreach (var entry in entries.Values.Where(e => e.Recovery is not null && seen.Contains(e.Id)))
                {
                    var pending = entry.Recovery!;
                    if (!pending.SawAbsence || pending.Queued || !MatchesRecoveryIdentity(entry, pending)) continue;
                    if (playbackControlBusy || entries.Values.Any(e => e.Wanted && IsCasting(e) &&
                        (e.Speaker?.Transport ?? e.Preferences.Transport) == "MiPlay" && e.Service.ReceiverPaused))
                    {
                        entry.Status = entry.Status with { Message = "已重新发现，继续投放后自动补连" };
                        continue;
                    }
                    QueueRecoveryLocked(entry, pending);
                }
                var count = entries.Values.Count(e => e.Online);
                discoveryMessage = count > 0 ? $"{count} 台音箱在线 · 自动发现中" : "正在持续查找 · 请将音箱与电脑连接到同一网络";
                // Discovery metadata alone need not write the settings on every scan.
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (sync) discoveryMessage = "暂时无法扫描，稍后自动重试";
            store.Log("discovery", ex.Message);
        }
        finally { lock (sync) scanning = false; scanGate.Release(); Publish(); }
    }

    public async Task SetSelectedAsync(string id, bool selected)
    {
        var entry = Get(id);
        lock (sync)
        {
            if (selected && (entry.Speaker?.Transport ?? entry.Preferences.Transport) == "DLNA" && !settings.DlnaEnabled)
                throw new InvalidOperationException("请先在设置中开启 DLNA 设备发现。");
            if (selected && modeChanging) throw new InvalidOperationException("正在切换投放模式，请稍后选择音箱。");
            if (selected && entry.TopologyChanging) throw new InvalidOperationException("组合信息正在更新，请稍后重新选择。");
            if (selected && IsLocalReceiver(entry.Speaker)) throw new InvalidOperationException(LocalReceiverMessage);
            if (selected && !entry.Online) throw new InvalidOperationException("音箱离线，等待重新发现后再试。");
            var playbackTargets = GetPlaybackTargetsLocked();
            if (selected && !entry.Wanted && (playbackControlBusy || localPaused ||
                playbackTargets.Length > 0 && playbackTargets.All(e => e.Service.ReceiverPaused)))
                throw new InvalidOperationException("请先继续投放，再加入音箱。");
            entry.Wanted = selected;
            if (!selected) { entry.Recovery = null; entry.StartCancellation?.Cancel(); }
            CancelUnanchoredRecoveriesLocked();
        }
        Publish();
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (!entry.Wanted) await entry.Service.StopAsync().ConfigureAwait(false);
            else if (entry.Service.Status.State is DesktopCastState.Idle or DesktopCastState.Error)
                await StartEntryAsync(entry).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); Publish(); }
    }

    public async Task SetGroupSelectedAsync(string groupId, bool selected)
    {
        Entry[] members;
        lock (sync)
        {
            if (string.IsNullOrWhiteSpace(groupId)) throw new ArgumentException("未识别到立体声组合。");
            members = entries.Values.Where(e => e.Preferences.GroupId == groupId).ToArray();
            if (members.Length == 0) throw new InvalidOperationException("立体声组合已不在列表中。");
            if (selected && members.Any(e => IsLocalReceiver(e.Speaker))) throw new InvalidOperationException(LocalReceiverMessage);
            if (selected && (members.Length != 2 || members.Any(e => !e.Online) ||
                !members.Any(e => e.Preferences.Channel == "left") || !members.Any(e => e.Preferences.Channel == "right")))
                throw new InvalidOperationException("等待立体声组合的左右音箱都上线后再投放。");
            if (selected && members.All(e => !e.Wanted))
            {
                var saved = members.Select(e => e.Preferences.Volume).Where(v => v.HasValue).Select(v => v!.Value).ToArray();
                if (saved.Length > 0 && members.Any(e => e.Preferences.Volume != saved.Min()))
                {
                    // Older versions saved independent levels. Use the lower level on a fresh
                    // group start; never raise volume or change it merely during discovery.
                    foreach (var entry in members)
                    {
                        entry.Preferences = entry.Preferences with { Volume = saved.Min() };
                        settings.Speakers![entry.Id] = entry.Preferences;
                    }
                    SaveSettings();
                }
            }
        }
        await Task.WhenAll(members.Select(e => SetSelectedAsync(e.Id, selected))).ConfigureAwait(false);
    }

    public async Task SetVolumeAsync(string id, int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        var entry = Get(id);
        string groupId; lock (sync) groupId = entry.Preferences.GroupId;
        // A stereo member is never adjusted independently, including through an older UI.
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            await SetGroupVolumeAsync(groupId, volume).ConfigureAwait(false);
            return;
        }
        lock (sync) { entry.Preferences = entry.Preferences with { Volume = volume }; entry.Service.RequestVolume(volume); Save(entry); }
        Publish();
        await ApplyVolumeAsync(entry, volume).ConfigureAwait(false);
    }

    public async Task SetGroupVolumeAsync(string groupId, int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        if (string.IsNullOrWhiteSpace(groupId)) throw new ArgumentException("未识别到立体声组合。");
        await groupVolumeGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            Entry[] members;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                members = entries.Values.Where(e => e.Preferences.GroupId == groupId).ToArray();
                if (members.Length == 0) throw new InvalidOperationException("立体声组合已不在列表中。");
                foreach (var entry in members)
                {
                    entry.Preferences = entry.Preferences with { Volume = volume };
                    entry.Service.RequestVolume(volume);
                    settings.Speakers![entry.Id] = entry.Preferences;
                }
                SaveSettings();
            }
            Publish();
            // The same absolute volume is applied to every member. A delayed acknowledgement
            // is handled by each service without stopping either audio stream.
            await Task.WhenAll(members.Select(e => ApplyVolumeAsync(e, volume))).ConfigureAwait(false);
        }
        finally { groupVolumeGate.Release(); Publish(); }
    }

    private async Task ApplyVolumeAsync(Entry entry, int volume)
    {
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try { await entry.Service.SetVolumeAsync(volume, lifetime.Token).ConfigureAwait(false); }
        finally { entry.Gate.Release(); }
    }

    private static bool IsCasting(Entry entry) => entry.Status.State is DesktopCastState.Casting or DesktopCastState.Paused;

    // Called under sync. A firmware-managed stereo pair is one logical volume target.
    private VolumeTarget[] GetVolumeTargetsLocked()
    {
        return entries.Values.Where(e => e.Wanted && IsCasting(e))
            .GroupBy(e => string.IsNullOrEmpty(e.Preferences.GroupId) ? "device:" + e.Id : "group:" + e.Preferences.GroupId,
                StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Key = g.Key, Members = g.ToArray() })
            .Where(g => g.Members.All(e => !e.Service.HasUnconfirmedVolume &&
                (e.Service.VolumeControlValue ?? e.Preferences.Volume) is >= 0 and <= 100))
            .Select(g => new VolumeTarget(g.Key, g.Members,
                g.Members.Min(e => (e.Service.VolumeControlValue ?? e.Preferences.Volume)!.Value)))
            .ToArray();
    }

    public async Task SetMasterVolumeAsync(int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        var requestRevision = Interlocked.Increment(ref masterVolumeRevision);
        await masterVolumeGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (requestRevision != Volatile.Read(ref masterVolumeRevision)) return;
            VolumeTarget[] targets;
            Dictionary<string, int> levels;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                targets = GetVolumeTargetsLocked();
                if (targets.Length == 0) return;
                var current = targets.Max(t => t.Volume);
                if (current > 0)
                    foreach (var target in targets) mutedBalance[target.Key] = (double)target.Volume / current;
                levels = targets.ToDictionary(t => t.Key, t => Math.Clamp((int)Math.Round(volume *
                    (current > 0 ? (double)t.Volume / current : mutedBalance.GetValueOrDefault(t.Key, 1))), 0, 100),
                    StringComparer.OrdinalIgnoreCase);
            }
            await Task.WhenAll(targets.Select(t => string.IsNullOrEmpty(t.Members[0].Preferences.GroupId)
                ? SetVolumeAsync(t.Members[0].Id, levels[t.Key])
                : SetGroupVolumeAsync(t.Members[0].Preferences.GroupId, levels[t.Key]))).ConfigureAwait(false);
        }
        finally { masterVolumeGate.Release(); Publish(); }
    }

    private Entry[] GetPlaybackTargetsLocked() => entries.Values.Where(e => e.Wanted && IsCasting(e) &&
        (e.Speaker?.Transport ?? e.Preferences.Transport) == "MiPlay" && e.Service.SupportsPlaybackControl).ToArray();

    private bool HasStartingMiPlayLocked() => entries.Values.Any(e => e.Wanted && !IsCasting(e) &&
        (e.Speaker?.Transport ?? e.Preferences.Transport) == "MiPlay" &&
        e.Status.State is not (DesktopCastState.Error or DesktopCastState.Stopping or DesktopCastState.WaitingForDevice));

    public async Task SetPlaybackPausedAsync(bool paused)
    {
        await playbackControlGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        Entry[] targets = [];
        var controlStarted = false;
        var completed = false;
        try
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (HasStartingMiPlayLocked()) throw new InvalidOperationException("正在连接音箱，请连接完成后再控制投放暂停。");
                targets = GetPlaybackTargetsLocked();
                if (targets.Length == 0 && localSelected.Count == 0) throw new InvalidOperationException("当前没有可控制的播放。");
                playbackControlBusy = true;
                controlStarted = true;
                foreach (var target in targets) target.Service.RequestPlaybackPause(paused);
            }
            if (paused) localPlayback?.SetPaused(true);
            Publish();
            var identities = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var controls = targets.Where(e => identities.Add(e.Service.PlaybackControlIdentity!)).ToArray();
            await Task.WhenAll(controls.Select(e => e.Service.SetPlaybackPausedAsync(paused, lifetime.Token))).ConfigureAwait(false);
            completed = true;
        }
        catch
        {
            lock (sync)
            {
                foreach (var target in targets) target.Service.RequestPlaybackPause(target.Service.ReceiverPaused);
            }
            throw;
        }
        finally
        {
            foreach (var target in targets) target.Service.RefreshPlaybackState();
            lock (sync)
            {
                if (controlStarted)
                {
                    localPaused = localSelected.Count > 0 &&
                        (completed ? paused : targets.Length > 0 && targets.All(e => e.Service.ReceiverPaused));
                    localPlayback?.SetPaused(localPaused);
                }
                playbackControlBusy = false;
            }
            playbackControlGate.Release();
            Publish();
        }
    }

    public async Task SetDelayAsync(string id, int milliseconds)
    {
        if (milliseconds is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        var entry = Get(id);
        if ((entry.Speaker?.Transport ?? entry.Preferences.Transport) == "DLNA")
            throw new NotSupportedException("DLNA 不支持 MiPlay 延迟微调。");
        long revision;
        lock (sync)
        {
            if (entry.Preferences.DelayMilliseconds == milliseconds) return;
            entry.Preferences = entry.Preferences with { DelayMilliseconds = milliseconds };
            revision = ++entry.DelayRevision;
            Save(entry);
        }
        Publish();
        await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            // Drop superseded slider requests before sending. A slow receiver must
            // not build a queue of obsolete offsets or repeat the final target.
            lock (sync) { if (revision != entry.DelayRevision) return; }
            await entry.Service.SetDelayAsync(milliseconds, lifetime.Token).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); Publish(); }
    }
    public async Task SetGroupDelayAsync(string groupId, int milliseconds)
    {
        if (milliseconds is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        string[] members;
        lock (sync) { members = entries.Values.Where(e => e.Preferences.GroupId == groupId).Select(e => e.Id).ToArray(); }
        if (members.Length == 0) throw new InvalidOperationException("立体声组合已不在列表中。");
        await Task.WhenAll(members.Select(id => SetDelayAsync(id, milliseconds))).ConfigureAwait(false);
    }
    public async Task SetMutedAsync(bool muted)
    {
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            bool stopLocalPlayback;
            lock (sync)
            {
                if (muted && settings.AudioSource?.Mode == "input")
                    throw new NotSupportedException("虚拟声卡输入模式不支持静音采集源，请通过系统输出路由选择本机是否出声。");
                if (settings.MuteLocalOutput == muted) return;
                stopLocalPlayback = !muted && settings.AudioSource?.Mode == "process";
                if (stopLocalPlayback && localSelected.Count > 0)
                    throw new InvalidOperationException("请先停止本机同步输出，再打开应用直接出声。");
            }
            await platform.SetMutedAsync(muted, lifetime.Token).ConfigureAwait(false);
            if (stopLocalPlayback) localPlayback?.EndCapture();
            lock (sync) { settings = settings with { MuteLocalOutput = muted }; SaveSettings(); }
        }
        finally { configurationGate.Release(); Publish(); }
    }
    public async Task SetSynchronizedPlaybackAsync(bool enabled)
    {
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                if (settings.SynchronizedPlayback == enabled) return;
                modeChanging = true;
            }
            await StopAllAsync().ConfigureAwait(false);
            lock (sync)
            {
                settings = settings with { SynchronizedPlayback = enabled };
                SaveSettings();
            }
            store.Log("playback-mode", enabled ? "shared-timeline" : "legacy-independent");
        }
        finally { lock (sync) modeChanging = false; configurationGate.Release(); Publish(); }
    }
    public async Task SetAudioBitRateAsync(int value)
    {
        MiPlayAudioQuality.Validate(value);
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            lock (sync) { if (settings.AudioBitRate == value) return; modeChanging = true; }
            await StopAllAsync().ConfigureAwait(false);
            lock (sync) { settings = settings with { AudioBitRate = value }; SaveSettings(); }
        }
        finally { lock (sync) modeChanging = false; configurationGate.Release(); Publish(); }
    }
    public async Task StopAllAsync()
    {
        Entry[] all;
        lock (sync)
        {
            all = entries.Values.ToArray();
            mutedBalance.Clear();
            foreach (var entry in all) { entry.Wanted = false; entry.Recovery = null; entry.StartCancellation?.Cancel(); }
        }
        Publish();
        await Task.WhenAll(StopLocalOutputsAsync(), Task.WhenAll(all.Select(async entry =>
        {
            await entry.Gate.WaitAsync().ConfigureAwait(false);
            try { await entry.Service.StopAsync().ConfigureAwait(false); }
            finally { entry.Gate.Release(); }
        }))).ConfigureAwait(false);
    }
    public async Task RefreshAudioSourcesAsync()
    {
        if (!await audioSourcesGate.WaitAsync(0, lifetime.Token).ConfigureAwait(false)) return;
        try
        {
            var devices = await Task.Run(platform.GetOutputDevices, lifetime.Token).ConfigureAwait(false);
            var inputs = await Task.Run(platform.GetInputDevices, lifetime.Token).ConfigureAwait(false);
            var processes = await Task.Run(platform.GetCandidateProcesses, lifetime.Token).ConfigureAwait(false);
            await UpdateOutputDevicesAsync(devices).ConfigureAwait(false);
            lock (sync) { inputDevices = inputs; candidateProcesses = processes; }
        }
        finally { audioSourcesGate.Release(); Publish(); }
    }
    public async Task SetAudioSourceAsync(DesktopAudioSource source)
    {
        source.Validate();
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            // Resolve before stopping: an invalid source must not interrupt healthy playback.
            var selection = await Task.Run(() => source.Resolve(platform), lifetime.Token).ConfigureAwait(false);
            if (selection is CaptureSelection.Process process)
            {
                long? birth = null;
                try { using var running = System.Diagnostics.Process.GetProcessById(process.ProcessId); birth = running.StartTime.ToUniversalTime().Ticks; }
                catch (Exception) { /* Platform capture still verifies liveness before starting. */ }
                source = source with { ProcessName = process.DisplayName, ProcessStartedAtUtcTicks = birth };
            }
            lock (sync) { if (settings.AudioSource == source) return; modeChanging = true; }
            await StopAllAsync().ConfigureAwait(false);
            if (source.Mode == "input")
                await platform.SetMutedAsync(false, lifetime.Token).ConfigureAwait(false);
            lock (sync) { settings = settings with { AudioSource = source,
                MuteLocalOutput = source.Mode == "input" ? false : settings.MuteLocalOutput }; SaveSettings(); }
        }
        finally { lock (sync) modeChanging = false; configurationGate.Release(); Publish(); }
    }
    public async Task SetChannelRouteAsync(string id, string route)
    {
        if (route is not ("Stereo" or "LeftAsMono" or "RightAsMono"))
            throw new ArgumentException("请选择立体声、左声道或右声道。");
        var entry = Get(id);
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                if (!string.IsNullOrEmpty(entry.Preferences.GroupId)) throw new InvalidOperationException("官方立体声组合由音箱管理左右声道。");
                if (entry.Preferences.ChannelRoute == route) return;
                modeChanging = true;
            }
            await StopAllAsync().ConfigureAwait(false);
            lock (sync) { entry.Preferences = entry.Preferences with { ChannelRoute = route }; Save(entry); }
        }
        finally { lock (sync) modeChanging = false; configurationGate.Release(); Publish(); }
    }
    public void SetLoudness(DesktopLoudnessOptions options)
    {
        if (loudness is null) throw new NotSupportedException("此平台未启用逐曲响度均衡。");
        options = options.Validated();
        lock (sync)
        {
            if (settings.Loudness == options) return;
            settings = settings with { Loudness = options };
            SaveSettings();
            loudness.SetOptions(options);
        }
        Publish();
    }

    public async Task SetDlnaEnabledAsync(bool enabled)
    {
        await configurationGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            Entry[] stop;
            lock (sync)
            {
                modeChanging = true;
                stop = enabled ? [] : entries.Values.Where(e => (e.Speaker?.Transport ?? e.Preferences.Transport) == "DLNA").ToArray();
            }
            foreach (var entry in stop) await SetSelectedAsync(entry.Id, false).ConfigureAwait(false);
            lock (sync)
            {
                settings = settings with { DlnaEnabled = enabled }; SaveSettings();
                foreach (var entry in stop) entry.Online = false;
                if (discovery is SpeakerDiscovery network) network.DlnaEnabled = enabled;
            }
        }
        finally { lock (sync) modeChanging = false; configurationGate.Release(); Publish(); }
        await RefreshAsync().ConfigureAwait(false);
    }
    private void SaveSettings() => store.Save(settings with {
        // PIDs are session-local identities, never restore one after an app restart.
        AudioSource = settings.AudioSource is { Mode: "process" } ? new DesktopAudioSource() : settings.AudioSource });

    public string Export() => store.Export(null);

    private const string LocalReceiverMessage = "这是本机接收器。请在设置中选择本机同步输出。";

    private bool IsLocalReceiver(Speaker? speaker) => localPlayback is not null && speaker?.IsLocalReceiver == true;

    private ICastSession CreateSession(Speaker speaker)
    {
        lock (sync)
        {
            if (IsLocalReceiver(speaker)) throw new InvalidOperationException(LocalReceiverMessage);
            if (speaker.Transport == "DLNA") return new DlnaCastSession(platform);
            var transport = new NativeCastSession(platform, mediaState);
            return settings.SynchronizedPlayback ? new GroupCastSession(transport, group) : transport;
        }
    }

    private Entry CreateEntry(string id, SpeakerPreferences preferences)
    {
        var service = new CastService(platform, discovery, sessionFactory, encoderPath,
            retryDelay: retryDelay,
            source: () => { lock (sync) return settings.AudioSource ?? new(); },
            speakerSessionFactory: sessionFactory is null ? CreateSession : null);
        var entry = new Entry(id, preferences, service);
        service.ReceiverVolumeObserved += (_, volume) =>
        {
            lock (sync)
            {
                if (disposed || !entry.Wanted) return;
                if (entry.Preferences.Volume != volume)
                {
                    entry.Preferences = entry.Preferences with { Volume = volume };
                    Save(entry);
                }
            }
            Publish();
        };
        service.ReceiverIdentityObserved += (_, identity) =>
        {
            lock (sync)
            {
                if (disposed || !entry.Wanted) return;
                if (discovery is SpeakerDiscovery network) network.ObserveIdentity(id, identity);
                ApplyIdentity(entry, identity);
            }
            Publish();
        };
        service.StatusChanged += (_, status) =>
        {
            lock (sync)
            {
                if (!ReferenceEquals(service.Status, status)) return;
                entry.Status = status;
                if (status.State == DesktopCastState.Error)
                {
                    if (entry.Wanted && service.CanAwaitRediscovery && status.Failure == DesktopFailure.Offline &&
                        (entry.Speaker?.Transport ?? entry.Preferences.Transport) == "MiPlay" && HasHealthyCompanionLocked(entry))
                    {
                        entry.Recovery = new(entry.Preferences.GroupId, entry.Preferences.Channel)
                            { SawAbsence = entry.AbsenceConfirmed };
                        entry.Status = status with { State = DesktopCastState.WaitingForDevice,
                            Message = "重连未成功，等待音箱重新上线" };
                        if (discovery is SpeakerDiscovery network) network.InvalidateIdentity(entry.Id);
                    }
                    else { entry.Wanted = false; entry.Recovery = null; }
                }
                else if (status.State is DesktopCastState.Casting or DesktopCastState.Paused or DesktopCastState.Idle)
                    entry.Recovery = null;
                CancelUnanchoredRecoveriesLocked();
                if (!entries.Values.Any(e => e.Wanted && e.Status.State is not (DesktopCastState.Idle or DesktopCastState.Error)))
                    mutedBalance.Clear();
            }
            store.Log("speaker", $"{id}: {status.Message}", status);
            Publish();
        };
        return entry;
    }

    // Pending intent is session-local. Discovery never starts a new, unselected target.
    private bool HasHealthyCompanionLocked(Entry entry) => entries.Values.Any(other =>
        !ReferenceEquals(entry, other) && other.Wanted && IsCasting(other) &&
        (other.Speaker?.Transport ?? other.Preferences.Transport) == "MiPlay");

    private void CancelUnanchoredRecoveriesLocked()
    {
        foreach (var entry in entries.Values.Where(e => e.Recovery is not null).ToArray())
        {
            if (entry.Wanted && HasHealthyCompanionLocked(entry)) continue;
            entry.Recovery = null; entry.Wanted = false; entry.StartCancellation?.Cancel();
            if (entry.Status.State == DesktopCastState.WaitingForDevice)
                entry.Status = entry.Status with { State = DesktopCastState.Error,
                    Message = "其他投放已结束，请重新选择音箱。" };
        }
    }

    private bool MatchesRecoveryIdentity(Entry entry, PendingRecovery pending) =>
        !IsLocalReceiver(entry.Speaker) && entry.Preferences.Transport == "MiPlay" && entry.Preferences.GroupId == pending.GroupId &&
        entry.Preferences.Channel == pending.Channel && (string.IsNullOrEmpty(pending.GroupId) ||
            entry.Speaker?.Identity is { HasGroupInfo: true } identity && identity.GroupId == pending.GroupId &&
            identity.Channel == pending.Channel);

    // Called under sync; network work runs independently of scanning and healthy routes.
    private void QueueRecoveryLocked(Entry entry, PendingRecovery pending)
    {
        if (!entry.Wanted || !HasHealthyCompanionLocked(entry) || modeChanging || entry.TopologyChanging) return;
        pending.Queued = true;
        entry.Status = entry.Status with { State = DesktopCastState.Reconnecting, Message = "重新发现音箱，正在补连…" };
        recoveryTasks.RemoveAll(t => t.IsCompleted);
        recoveryTasks.Add(Task.Run(async () =>
        {
            try
            {
                // The terminal status callback can precede disposal of the old transport.
                await entry.Service.WaitForCompletionAsync().WaitAsync(lifetime.Token).ConfigureAwait(false);
                await entry.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    lock (sync)
                    {
                        if (!ReferenceEquals(entry.Recovery, pending) || !entry.Wanted || !entry.Online ||
                            modeChanging || entry.TopologyChanging || !HasHealthyCompanionLocked(entry) ||
                            !MatchesRecoveryIdentity(entry, pending)) return;
                        if (playbackControlBusy || entries.Values.Any(e => e.Wanted && IsCasting(e) &&
                            (e.Speaker?.Transport ?? e.Preferences.Transport) == "MiPlay" && e.Service.ReceiverPaused))
                        {
                            entry.Status = entry.Status with { State = DesktopCastState.WaitingForDevice,
                                Message = "已重新发现，继续投放后自动补连" };
                            return;
                        }
                        // All healthy peers have resumed. A stale pre-disconnect intent must
                        // not pause the group when this member returns.
                        entry.Service.RequestPlaybackPause(false);
                    }
                    await StartEntryAsync(entry, rediscovered: true).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        bool cancelled;
                        lock (sync) cancelled = !entry.Wanted && entry.Status.State is
                            DesktopCastState.Connecting or DesktopCastState.Reconnecting;
                        if (cancelled) await entry.Service.StopAsync("已取消自动补连").ConfigureAwait(false);
                    }
                    finally { entry.Gate.Release(); }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested || !entry.Wanted) { }
            catch (Exception ex)
            {
                store.Log("recovery", ex.Message);
                lock (sync)
                {
                    if (ReferenceEquals(entry.Recovery, pending))
                    {
                        entry.Recovery = null; entry.Wanted = false;
                        entry.Status = new(DesktopCastState.Error, "自动补连失败，请重新选择音箱。", DesktopFailure.Offline);
                    }
                }
            }
            finally
            {
                lock (sync)
                {
                    pending.Queued = false;
                    if (ReferenceEquals(entry.Recovery, pending) && entry.Wanted &&
                        entry.Status.State == DesktopCastState.Reconnecting &&
                        entry.Service.Status.State == DesktopCastState.Error)
                        entry.Status = entry.Status with { State = DesktopCastState.WaitingForDevice,
                            Message = "等待音箱重新上线" };
                }
                Publish();
            }
        }));
    }

    // Called under sync. Identity changes never silently move a running route into a new group.
    private void ApplyIdentity(Entry entry, SpeakerIdentity identity)
    {
        var before = entry.Preferences;
        if (!identity.HasGroupInfo) identity = identity with {
            GroupId = before.GroupId, GroupName = before.GroupName, Channel = before.Channel };
        if (!string.IsNullOrEmpty(before.GroupId) && identity.GroupId == before.GroupId &&
            identity.Channel is not ("left" or "right")) identity = identity with { Channel = before.Channel };
        var topologyChanged = before.GroupId != identity.GroupId ||
            (!string.IsNullOrEmpty(before.GroupId) && before.Channel != identity.Channel);
        var affected = topologyChanged ? entries.Values.Where(e => ReferenceEquals(e, entry) ||
            (!string.IsNullOrEmpty(before.GroupId) && e.Preferences.GroupId == before.GroupId)).ToArray() : [];
        entry.Preferences = before with {
            Name = string.IsNullOrWhiteSpace(identity.Name) ? before.Name : identity.Name,
            Model = string.IsNullOrWhiteSpace(identity.Model) ? before.Model : identity.Model,
            GroupId = identity.GroupId, GroupName = identity.GroupName, Channel = identity.Channel,
            ChannelRoute = string.IsNullOrEmpty(identity.GroupId) ? before.ChannelRoute : "Stereo" };
        if (entry.Speaker is { } speaker) entry.Speaker = speaker with { Identity = identity, Name = entry.Preferences.Name, Model = entry.Preferences.Model };
        if (entry.Preferences != before) Save(entry);
        if (topologyChanged && discovery is SpeakerDiscovery network)
            foreach (var member in affected) network.InvalidateIdentity(member.Id);
        var stopping = affected.Where(e => e.Wanted && !e.TopologyChanging).ToArray();
        if (stopping.Length == 0) return;
        foreach (var member in stopping)
        {
            member.Wanted = false; member.Recovery = null; member.TopologyChanging = true; member.StartCancellation?.Cancel();
        }
        topologyStops.RemoveAll(t => t.IsCompleted);
        topologyStops.Add(Task.Run(async () =>
        {
            foreach (var member in stopping)
            {
                await member.Gate.WaitAsync().ConfigureAwait(false);
                try { await member.Service.StopAsync("组合信息已变化，请重新选择音箱。").ConfigureAwait(false); }
                catch (Exception ex) { store.Log("group-change", ex.Message); }
                finally
                {
                    lock (sync) member.TopologyChanging = false;
                    member.Gate.Release();
                }
            }
            Publish();
        }));
    }
    private async Task StartEntryAsync(Entry entry, bool rediscovered = false)
    {
        CancellationToken token;
        Speaker speaker;
        int delay, audioBitRate;
        AudioChannelRoute route;
        lock (sync)
        {
            entry.StartCancellation?.Dispose();
            entry.StartCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            if (!entry.Wanted) return;
            token = entry.StartCancellation.Token;
            speaker = entry.Speaker ?? throw new InvalidOperationException("等待音箱重新上线。");
            delay = entry.Preferences.DelayMilliseconds;
            audioBitRate = settings.AudioBitRate;
            route = Enum.Parse<AudioChannelRoute>(entry.Preferences.ChannelRoute);
            Save(entry);
        }
        try
        {
            int? volume; lock (sync) volume = entry.Preferences.Volume;
            if (volume is { } value) await entry.Service.SetVolumeAsync(value, token).ConfigureAwait(false);
            if (rediscovered) await entry.Service.ResumeAfterRediscoveryAsync(speaker, token, delay, audioBitRate, route).ConfigureAwait(false);
            else await entry.Service.StartAsync(speaker, token, delay, audioBitRate, route).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            store.Log("start", ex.Message);
            if (rediscovered) throw;
        }
    }
    private Entry Get(string id)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return entries.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException("未发现这台音箱。");
        }
    }
    private void Save(Entry entry) { settings.Speakers![entry.Id] = entry.Preferences; SaveSettings(); }
    private void Publish() => Changed?.Invoke(this, Snapshot);
    private async void OnSuspending(object? sender, EventArgs args)
    {
        try { await StopAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { store.Log("sleep", ex.Message); }
    }
    public async ValueTask DisposeAsync()
    {
        lock (sync) { if (disposed) return; disposed = true; }
        platform.Suspending -= OnSuspending;
        lifetime.Cancel();
        await StopAllAsync().ConfigureAwait(false);
        if (discoveryTask is not null) await discoveryTask.ConfigureAwait(false);
        await scanGate.WaitAsync().ConfigureAwait(false); scanGate.Release();
        await audioSourcesGate.WaitAsync().ConfigureAwait(false); audioSourcesGate.Release();
        Task[] topology; lock (sync) topology = topologyStops.ToArray();
        await Task.WhenAll(topology).ConfigureAwait(false);
        Task[] recovering; lock (sync) recovering = recoveryTasks.ToArray();
        await Task.WhenAll(recovering).ConfigureAwait(false);
        foreach (var entry in entries.Values) { await entry.Service.DisposeAsync().ConfigureAwait(false); entry.StartCancellation?.Dispose(); }
        await masterVolumeGate.WaitAsync().ConfigureAwait(false); masterVolumeGate.Release();
        await playbackControlGate.WaitAsync().ConfigureAwait(false); playbackControlGate.Release();
        await group.DisposeAsync().ConfigureAwait(false);
        await configurationGate.WaitAsync().ConfigureAwait(false);
        try { await platform.DisposeAsync().ConfigureAwait(false); }
        finally { configurationGate.Release(); }
        lifetime.Dispose();
    }
    private sealed class Entry(string id, SpeakerPreferences preferences, CastService service)
    {
        public string Id = id;
        public SpeakerPreferences Preferences = preferences;
        public CastService Service = service;
        public Speaker? Speaker;
        public bool Online, Wanted, TopologyChanging;
        public DateTimeOffset LastSeen;
        public DateTimeOffset? MissingSince;
        public bool AbsenceConfirmed;
        public PendingRecovery? Recovery;
        public long DelayRevision;
        public CastStatus Status = new(DesktopCastState.Idle, "点选加入投放");
        public SemaphoreSlim Gate = new(1, 1);
        public CancellationTokenSource? StartCancellation;
    }
    private sealed class PendingRecovery(string groupId, string channel)
    {
        public string GroupId { get; } = groupId;
        public string Channel { get; } = channel;
        public bool SawAbsence, Queued;
    }
    private sealed record VolumeTarget(string Key, Entry[] Members, int Volume);
}
