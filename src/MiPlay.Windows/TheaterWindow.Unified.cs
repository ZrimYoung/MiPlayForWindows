using System.Text.Json;
using DLNACast.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;
using MiPlay.Windows.Unified;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    private readonly SemaphoreSlim unifiedSelectionGate = new(1, 1);
    private readonly Dictionary<string, OutputSettings> unifiedLocalSettings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> unifiedFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> unifiedDesired = new(StringComparer.OrdinalIgnoreCase);
    private WindowsTheaterLocalOutputs? unifiedLocals;
    private TheaterPlaybackScene? unifiedScene;
    private int? unifiedSceneProcessId;
    private bool unifiedSceneRoutesSystemOutput;
    private UnifiedPlaybackMode unifiedMode;
    private bool unifiedSession, unifiedBusy, unifiedRequiresApply;
    private string unifiedOnline = "";
    private string? unifiedLocalBlocked;
    private string UnifiedLocalPath => Path.Combine(Path.GetDirectoryName(profilePath)!, "unified-local-outputs.json");

    internal Func<IReadOnlyList<TheaterCaptureEndpoint>> UnifiedPlaybackEndpoints { get; set; } = WindowsTheaterLocalOutput.GetPlaybackEndpoints;
    internal Func<WindowsTheaterLocalOutputSettings, IWindowsTheaterLocalOutput>? UnifiedLocalFactory { get; set; }
    internal Func<string, float, Action<TheaterCaptureReading>?, TheaterCaptureMode, CancellationToken,
        TheaterSurroundMode, bool, IAsyncEnumerable<TheaterAudioBlock>> UnifiedSystemCapture { get; set; } = WindowsTheaterCapture.ReadSystemAsync;
    internal Func<string, TheaterPlaybackScene, Action<TheaterCaptureReading>, bool,
        IAsyncEnumerable<TheaterAudioBlock>> UnifiedSceneCapture { get; set; }
    internal Func<XamlRoot?>? UnifiedDialogRoot { get; set; }
    internal Action? ShowUnifiedOwner { get; set; }
    internal bool UnifiedEditorMode { get; set; } = true;
    public event Action? Changed;
    bool IUnifiedOutputBackend.IsPlaying => unifiedSession && playback is not null;
    bool IUnifiedOutputBackend.IsBusy => unifiedBusy || audition is not null || calibrating || preview is not null;
    bool IUnifiedOutputBackend.RequiresApply => unifiedRequiresApply;
    bool IUnifiedOutputBackend.CanSwitchModeInPlace => CanSwitchUnifiedScene;
    string IUnifiedOutputBackend.Status => unifiedRequiresApply ? "声道或输出配置已变化，请应用并重新投放" :
        Error.IsOpen ? Error.Message : !unifiedSession ? "选择输出设备后开始播放" : Status.Text;

    private void InitializeUnifiedOutputs()
    {
        try
        {
            foreach (var saved in JsonSerializer.Deserialize<OutputSettings[]>(File.ReadAllText(UnifiedLocalPath)) ?? [])
                if (saved.DeviceKey is { Length: > 0 } key) unifiedLocalSettings[key] = saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        if (localRow?.ToSettings() is { DeviceKey: { } legacy } old && !unifiedLocalSettings.ContainsKey(legacy))
            unifiedLocalSettings[legacy] = old;
        DashboardChanged += RaiseUnifiedChanged;
        controller.Changed += OnUnifiedDiscoveryChanged;
    }

    private void RaiseUnifiedChanged() => Changed?.Invoke();
    private void OnUnifiedDiscoveryChanged(object? sender, DesktopSnapshot snapshot) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (closing) return;
        RaiseUnifiedChanged();
        if (snapshot.Scanning || !unifiedSession || unifiedBusy) return;
        var online = string.Join("|", snapshot.Speakers.Where(s => s.Online).Select(s => s.Id).Order());
        if (online == unifiedOnline) return;
        unifiedOnline = online;
        try { await UpdateUnifiedSelectionAsync(unifiedDesired.ToArray()); }
        catch (Exception ex) { ShowError(ex.Message); }
    });

    IReadOnlyList<UnifiedOutputDescriptor> IUnifiedOutputBackend.GetOutputs()
    {
        var choices = GetNetworkChoices();
        // A pair and its members cannot be selected twice, even if an older layout saved a member separately.
        var paired = choices.Where(c => c.StereoPair).SelectMany(c => c.SpeakerIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        choices.RemoveAll(c => !c.StereoPair && c.SpeakerIds.Any(paired.Contains));
        var members = group.Members;
        var result = choices.Select(choice =>
        {
            var states = members.Where(m => choice.SpeakerIds.Contains(m.Assignment.SpeakerId, StringComparer.OrdinalIgnoreCase)).ToArray();
            var playing = states.Any(m => m.Status.State == DesktopCastState.Casting);
            var error = states.FirstOrDefault(m => m.Status.State == DesktopCastState.Error)?.Status.Message;
            var state = unifiedFailures.GetValueOrDefault(choice.Key!) ?? error ??
                (playing && choice.StereoPair && states.Count(m => m.Status.State == DesktopCastState.Casting) < 2
                    ? "部分成员正在投放 · 等待补连" : playing ? "正在投放" : "");
            return new UnifiedOutputDescriptor(choice.Key!, choice.Name, choice.Online, false, choice.StereoPair,
                choice.StereoPair ? string.Join(" · ", choice.Members.Select(m => $"{(m.Right ? "右" : "左")}：{m.Name}")) : "",
                playing, state);
        }).ToList();
        var local = ReadUnifiedLocalEndpoints();
        foreach (var endpoint in local)
            result.Add(new(LocalKey(endpoint.Id), endpoint.Name, true, true, false, "电脑播放设备",
                unifiedSession && unifiedLocals?.Contains(endpoint.Id) == true,
                unifiedFailures.GetValueOrDefault(LocalKey(endpoint.Id)) ?? ""));
        foreach (var saved in unifiedLocalSettings.Values.Where(s => s.DeviceKey is { } id && !local.Any(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
            result.Add(new(LocalKey(saved.DeviceKey!), saved.Name, false, true, false, "电脑播放设备已断开"));
        return result;
    }

    async Task IUnifiedOutputBackend.RefreshAsync()
    {
        await controller.RefreshAsync();
        RefreshNetworkChoices();
        if (unifiedSession && !unifiedBusy) await UpdateUnifiedSelectionAsync(unifiedDesired.ToArray());
        RaiseUnifiedChanged();
    }

    async Task IUnifiedOutputBackend.StartAsync(IReadOnlyCollection<string> keys, UnifiedPlaybackMode mode)
    {
        if (unifiedBusy) return;
        unifiedBusy = true;
        RaiseUnifiedChanged();
        try
        {
            if (playback is not null) await StopAsync();
            await StopInputDetectionAsync();
            unifiedMode = mode;
            unifiedDesired.Clear();
            unifiedDesired.UnionWith(keys);
            unifiedFailures.Clear();
            unifiedRequiresApply = false;
            Error.IsOpen = false;
            var choices = GetNetworkChoices();
            var snapshot = controller.Snapshot;
            BindCaptureSourceSnapshot(snapshot);
            var source = SelectUnifiedSource(snapshot, mode, out var captureId, allowLiveScene: true);
            activeCaptureId = captureId;
            unifiedSession = true;
            EnsureUnifiedLocals();
            foreach (var key in keys.Where(IsLocalKey)) TryAddUnifiedLocal(key);
            var assignments = BuildUnifiedAssignments(keys, choices);
            if (assignments.Count == 0 && unifiedLocals!.ActiveEndpointIds.Count == 0)
                throw new InvalidOperationException("请选择至少一个在线的播放目标。");
            var prepared = PreparedUnifiedMixes(choices.Where(c => c.Key is { } key && unifiedDesired.Contains(key)).ToArray());
            await StartAsync(source, assignments, [], null, captureId, false, false, prepared,
                suppressMedia: false);
            unifiedOnline = string.Join("|", snapshot.Speakers.Where(s => s.Online).Select(s => s.Id).Order());
        }
        catch
        {
            if (playback is not null) await StopAsync();
            else ClearUnifiedPlayback();
            throw;
        }
        finally { unifiedBusy = false; RaiseUnifiedChanged(); }
    }

    private IAsyncEnumerable<TheaterAudioBlock> SelectUnifiedSource(DesktopSnapshot snapshot, UnifiedPlaybackMode mode,
        out string? captureId, bool allowLiveScene = false)
    {
        var generation = ++captureGeneration;
        void Notify(TheaterCaptureReading reading) => OnReading(reading, generation);
        var surround = mode == UnifiedPlaybackMode.Cinema ? SurroundMode : TheaterSurroundMode.Original;
        if (allowLiveScene) processingScene = new(mode == UnifiedPlaybackMode.Cinema, SurroundStrength, SurroundMode);
        if (snapshot.AudioSource is { ProcessId: { } pid } app)
        {
            captureId = null;
            unifiedLocalBlocked = "单应用采集仍会由播放器在电脑直接出声。请切换为虚拟音频设备采集后选择电脑输出，避免重复播放。";
            if (allowLiveScene)
            {
                unifiedScene = processingScene;
                unifiedSceneProcessId = pid;
            }
            return WindowsTheaterApplicationCapture.ReadProcessedAsync(capturePlatform,
                new CaptureSelection.Process(pid, app.DisplayName) { StartedAt = app.ProcessStartedAt },
                SurroundStrength, surround, Notify, ProcessTrackLoudness, scene: allowLiveScene ? processingScene : null);
        }
        if (allowLiveScene && ResolveUnifiedSceneEndpoint(snapshot) is { } common)
        {
            captureId = common.Id;
            unifiedLocalBlocked = null;
            unifiedScene = processingScene;
            unifiedSceneRoutesSystemOutput = common.RouteSystemOutput;
            return UnifiedSceneCapture(common.Id, unifiedScene!, Notify, common.RouteSystemOutput);
        }
        if (mode == UnifiedPlaybackMode.Cinema && SelectedEndpoint is { } endpoint)
        {
            captureId = endpoint.Id;
            unifiedLocalBlocked = null;
            return ReadSource(endpoint.Id, SurroundStrength, Notify, (TheaterCaptureMode)CaptureFormat.SelectedIndex, default, surround);
        }
        if (mode == UnifiedPlaybackMode.Cinema)
        {
            var routed = snapshot.AudioRoute is { Mode: DesktopAudioRouteMode.Virtual, VirtualEndpointId: not null };
            var outputId = routed ? snapshot.AudioRoute.VirtualEndpointId!
                : snapshot.FixedOutputDevice?.Id ?? (capturePlatform as IDesktopAudioPlatform)?.GetDefaultOutputDevice().Id
                    ?? throw new InvalidOperationException("无法确定播放端，请在设置中选择播放设备。");
            captureId = outputId;
            unifiedLocalBlocked = null;
            return UnifiedSystemCapture(outputId, SurroundStrength, Notify,
                (TheaterCaptureMode)CaptureFormat.SelectedIndex, default, surround, routed);
        }
        CaptureSelection selection;
        unifiedLocalBlocked = null;
        if (snapshot.AudioRoute is { Mode: DesktopAudioRouteMode.Virtual, VirtualEndpointId: { } virtualId })
        {
            captureId = virtualId;
            // Explicit output selection owns local monitoring, so the old implicit monitor must stay off.
            selection = new CaptureSelection.VirtualSystemMix(virtualId, MuteLocalOutput: true);
        }
        else
        {
            var output = snapshot.FixedOutputDevice ?? (capturePlatform as IDesktopAudioPlatform)?.GetDefaultOutputDevice()
                ?? throw new InvalidOperationException("无法确定系统播放设备，请在设置中选择播放设备。");
            captureId = output.Id;
            selection = new CaptureSelection.SystemMix(output.Id, output.DisplayName, snapshot.MuteLocalOutput);
        }
        return WindowsTheaterApplicationCapture.ReadProcessedAsync(capturePlatform, selection, SurroundStrength, surround,
            Notify, ProcessTrackLoudness, scene: allowLiveScene ? processingScene : null);
    }

    private (string Id, bool RouteSystemOutput)? ResolveUnifiedSceneEndpoint(DesktopSnapshot snapshot)
    {
        if (CaptureFormat.SelectedIndex != (int)TheaterCaptureMode.EndpointFormat || snapshot.AudioSource?.ProcessId is not null)
            return null;

        var virtualEndpoint = snapshot.AudioRoute is { Mode: DesktopAudioRouteMode.Virtual } route
            ? route.VirtualEndpointId : null;
        // The existing direct stereo path supports a specific pre-volume mute. Do not bypass it.
        if (virtualEndpoint is null && snapshot.MuteLocalOutput) return null;

        var output = virtualEndpoint ?? snapshot.FixedOutputDevice?.Id ??
            (capturePlatform as IDesktopAudioPlatform)?.GetDefaultOutputDevice().Id;
        if (output is null || SelectedEndpoint is { } selected &&
            !string.Equals(selected.Id, output, StringComparison.OrdinalIgnoreCase)) return null;
        return (output, virtualEndpoint is not null);
    }

    private bool CanSwitchUnifiedScene => unifiedScene is not null && unifiedSession && !unifiedBusy &&
        !unifiedRequiresApply && playback is { IsCancellationRequested: false };

    async Task<bool> IUnifiedOutputBackend.TrySwitchModeAsync(IReadOnlyCollection<string> keys, UnifiedPlaybackMode mode)
    {
        await unifiedSelectionGate.WaitAsync();
        try
        {
            if (!CanSwitchUnifiedScene || !unifiedDesired.SetEquals(keys) || !Enum.IsDefined(mode)) return false;
            var snapshot = controller.Snapshot;
            if (unifiedSceneProcessId is { } processId)
            {
                if (snapshot.AudioSource?.ProcessId != processId) return false;
            }
            else if (ResolveUnifiedSceneEndpoint(snapshot) is not { } input ||
                input.RouteSystemOutput != unifiedSceneRoutesSystemOutput ||
                !string.Equals(input.Id, activeCaptureId, StringComparison.OrdinalIgnoreCase)) return false;

            unifiedScene!.RequestMode(mode == UnifiedPlaybackMode.Cinema);
            unifiedMode = mode;
            RaiseUnifiedChanged();
            return true;
        }
        finally { unifiedSelectionGate.Release(); }
    }

    private List<TheaterSpeakerAssignment> BuildUnifiedAssignments(IEnumerable<string> keys, IReadOnlyList<OutputChoice> choices)
    {
        var result = new List<TheaterSpeakerAssignment>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys.Where(k => !IsLocalKey(k)))
        {
            if (choices.FirstOrDefault(c => c.Key == key) is not { } choice) continue;
            var mix = ResolveUnifiedMix(key);
            foreach (var member in choice.Members.Where(m => m.Online))
            {
                if (!used.Add(member.Id)) throw new InvalidOperationException("立体声组合与其成员不能重复选择。");
                var routed = choice.StereoPair ? PairMix(mix, member.Right) : mix;
                result.Add(new(member.Id, TheaterSpeakerRole.FrontLeft, EffectiveUnifiedDelay(key, member.Id),
                    GetUnifiedVolume(key), routed));
            }
        }
        return result;
    }

    private IReadOnlyList<TheaterStereoMix> PreparedUnifiedMixes(IReadOnlyList<OutputChoice> choices)
    {
        var mixes = new List<TheaterStereoMix>();
        // A live scene already reserves both modes for every selected output. Additional
        // default variants would start encoders that even the active broadcast waits for.
        if (unifiedScene is null)
        {
            var defaultMix = TheaterStereoMix.DefaultStereo;
            mixes.AddRange([defaultMix, PairMix(defaultMix, false), PairMix(defaultMix, true)]);
        }
        foreach (var choice in choices)
        {
            var mix = ResolveUnifiedMix(choice.Key!);
            if (choice.StereoPair) { mixes.Add(PairMix(mix, false)); mixes.Add(PairMix(mix, true)); }
            else mixes.Add(mix);
        }
        return mixes;
    }

    private static TheaterStereoMix PairMix(TheaterStereoMix mix, bool right)
    {
        var side = right ? 1 : -1;
        return mix with { DownmixSide = side, CinemaMix = mix.CinemaMix is { } cinema ? cinema with { DownmixSide = side } : null };
    }
    private TheaterStereoMix UnifiedDefaultMix() => unifiedScene is null ? TheaterStereoMix.DefaultStereo :
        TheaterStereoMix.DefaultStereo with { CinemaMix = TheaterStereoMix.DefaultStereo };

    private TheaterStereoMix ResolveUnifiedMix(string key)
    {
        if (unifiedScene is null && unifiedMode == UnifiedPlaybackMode.Standard) return TheaterStereoMix.DefaultStereo;
        var mix = UnifiedSettings(key)?.Mix;
        if (mix is null || mix.Left.Count + mix.Right.Count == 0) return UnifiedDefaultMix();
        return unifiedScene is null ? mix : TheaterStereoMix.DefaultStereo with { CinemaMix = mix };
    }

    Task IUnifiedOutputBackend.UpdateSelectionAsync(IReadOnlyCollection<string> keys) => UpdateUnifiedSelectionAsync(keys);
    private async Task UpdateUnifiedSelectionAsync(IReadOnlyCollection<string> keys)
    {
        await unifiedSelectionGate.WaitAsync();
        try
        {
            unifiedDesired.Clear();
            unifiedDesired.UnionWith(keys);
            if (!unifiedSession || playback is null || unifiedBusy) return;
            foreach (var id in unifiedLocals!.ActiveEndpointIds.Where(id => !unifiedDesired.Contains(LocalKey(id))).ToArray())
                unifiedLocals.Remove(id);
            foreach (var key in keys.Where(IsLocalKey)) if (!unifiedLocals.Contains(LocalId(key))) TryAddUnifiedLocal(key);
            var assignments = BuildUnifiedAssignments(keys, GetNetworkChoices());
            var desiredIds = assignments.Select(a => a.SpeakerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var member in group.Members.Where(m => !desiredIds.Contains(m.Assignment.SpeakerId)).ToArray())
                await group.RemoveMemberAsync(member.Assignment.SpeakerId);
            var online = controller.GetOnlineTheaterSpeakers();
            var choices = GetNetworkChoices();
            foreach (var assignment in assignments)
            {
                var key = choices.FirstOrDefault(c => c.SpeakerIds.Contains(assignment.SpeakerId))?.Key;
                try
                {
                    var member = group.Members.FirstOrDefault(m => m.Assignment.SpeakerId == assignment.SpeakerId);
                    if (member is not null)
                    {
                        if (member.Status.State is DesktopCastState.Error or DesktopCastState.Idle)
                            await group.RetryMemberAsync(assignment.SpeakerId);
                        if (key is not null) unifiedFailures.Remove(key);
                        continue;
                    }
                    if (localFeed is not null || group.Members.Count == 0) { unifiedRequiresApply = true; continue; }
                    await group.AddMemberAsync(assignment, online.First(s => s.Id == assignment.SpeakerId));
                    if (key is not null) unifiedFailures.Remove(key);
                }
                catch (Exception ex)
                {
                    if (key is not null) unifiedFailures[key] = ex.Message;
                    if (ex.Message.Contains("应用设置") || ex.Message.Contains("所有影院音箱均已离线")) unifiedRequiresApply = true;
                }
            }
            if (keys.Count == 0) await StopAsync();
        }
        finally { unifiedSelectionGate.Release(); RaiseUnifiedChanged(); }
    }

    Task IUnifiedOutputBackend.StopAsync() => StopAsync();
    private void EnsureUnifiedLocals()
    {
        if (unifiedLocals is not null) return;
        unifiedLocals = new(settings => UnifiedLocalFactory?.Invoke(settings) ?? new WindowsTheaterLocalOutput(
            settings.EndpointId, settings.Mix, settings.DelayMilliseconds, settings.Volume, settings.CaptureEndpointId,
            ReadLocalSyncReference));
        unifiedLocals.OutputFailed += (id, ex) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!unifiedSession) return;
            unifiedFailures[LocalKey(id)] = $"电脑输出中断：{ex.Message}";
            RaiseUnifiedChanged();
        });
    }
    private void TryAddUnifiedLocal(string key)
    {
        try
        {
            var id = LocalId(key);
            if (unifiedLocalBlocked is { } blocked) throw new InvalidOperationException(blocked);
            var device = ReadUnifiedLocalEndpoints().FirstOrDefault(d => d.Id == id);
            if (device is null) return;
            if (!unifiedLocalSettings.ContainsKey(id))
                unifiedLocalSettings[id] = new(id, device.Name, null, 1000, 25);
            unifiedLocals!.AddOrUpdate(id, ResolveUnifiedMix(key), EffectiveUnifiedDelay(key, id), GetUnifiedVolume(key), activeCaptureId);
            unifiedFailures.Remove(key);
        }
        catch (Exception ex) { unifiedFailures[key] = ex.Message; }
    }
    private void ClearUnifiedPlayback()
    {
        unifiedLocals?.Dispose();
        unifiedLocals = null;
        unifiedScene = null;
        processingScene = null;
        unifiedSceneProcessId = null;
        unifiedSceneRoutesSystemOutput = false;
        unifiedSession = unifiedRequiresApply = false;
        unifiedDesired.Clear();
        RaiseUnifiedChanged();
    }
    private static bool IsLocalKey(string key) => key.StartsWith("local:", StringComparison.OrdinalIgnoreCase);
    private IReadOnlyList<TheaterCaptureEndpoint> ReadUnifiedLocalEndpoints()
    {
        try { return UnifiedPlaybackEndpoints(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning($"无法刷新电脑播放设备：{ex.Message}");
            return [];
        }
    }
    private static string LocalKey(string id) => "local:" + id;
    private static string LocalId(string key) => key[6..];
    private OutputSettings? UnifiedSettings(string key) => IsLocalKey(key)
        ? unifiedLocalSettings.GetValueOrDefault(LocalId(key))
        : networkRows.FirstOrDefault(r => r.SavedDeviceKey == key)?.ToSettings();
    private int EffectiveUnifiedDelay(string key, string id)
    {
        var saved = UnifiedSettings(key);
        var previousDelay = IsLocalKey(key) ? 1000 : controller.Snapshot.Speakers.FirstOrDefault(s =>
            string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))?.DelayMilliseconds ?? 1000;
        return Math.Clamp(controller.Synchronization.Resolve(IsLocalKey(key) ? MiPlay.Desktop.OutputSynchronization.LocalKey(id) :
            MiPlay.Desktop.OutputSynchronization.SpeakerKey(id), saved?.DelayMilliseconds ?? previousDelay) + (saved?.DelayTrim ?? 0), 0, 2000);
    }
    private int GetUnifiedVolume(string key)
    {
        if (UnifiedSettings(key) is { } saved) return saved.Volume;
        var ids = GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.SpeakerIds ?? [];
        return controller.Snapshot.Speakers.FirstOrDefault(s => ids.Contains(s.Id))?.Volume ?? 25;
    }
    int IUnifiedOutputBackend.GetVolume(string key) => GetUnifiedVolume(key);
    int IUnifiedOutputBackend.GetDelay(string key)
    {
        var id = IsLocalKey(key) ? LocalId(key) : GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.Members.FirstOrDefault()?.Id;
        return id is null ? UnifiedSettings(key)?.DelayMilliseconds ?? 1000 : EffectiveUnifiedDelay(key, id);
    }
    string IUnifiedOutputBackend.GetChannelSummary(string key, UnifiedPlaybackMode mode)
    {
        var mix = UnifiedSettings(key)?.Mix;
        return mode == UnifiedPlaybackMode.Standard ? "立体声" : mix is null || mix.IsDownmix || mix.Left.Count + mix.Right.Count == 0
            ? "默认立体声 · 多声道下混" : $"左：{string.Join("、", mix.Left.Select(ChannelName))} · 右：{string.Join("、", mix.Right.Select(ChannelName))}";
    }
    async Task IUnifiedOutputBackend.SetVolumeAsync(string key, int value)
    {
        value = Math.Clamp(value, 0, 100);
        SaveUnifiedSettings(key, s => s with { Volume = value });
        if (IsLocalKey(key)) unifiedLocals?.SetVolume(LocalId(key), value);
        else if (unifiedSession)
            foreach (var id in GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.SpeakerIds ?? [])
                if (group.Members.Any(m => m.Assignment.SpeakerId == id)) await group.SetVolumeAsync(id, value);
        RaiseUnifiedChanged();
    }
    async Task IUnifiedOutputBackend.SetDelayAsync(string key, int value)
    {
        value = Math.Clamp(value, 0, 2000);
        var id = IsLocalKey(key) ? LocalId(key) : GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.Members.FirstOrDefault()?.Id;
        if (id is null) return;
        var saved = UnifiedSettings(key);
        string[] ids = IsLocalKey(key) ? [id] : GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.SpeakerIds ?? [id];
        var bases = ids.Select(member => EffectiveUnifiedDelay(key, member) - (saved?.DelayTrim ?? 0)).ToArray();
        var trim = Math.Clamp(value - bases[0], -bases.Min(), 2000 - bases.Max());
        SaveUnifiedSettings(key, s => s with { DelayTrim = trim });
        if (IsLocalKey(key)) unifiedLocals?.SetDelay(id, EffectiveUnifiedDelay(key, id));
        else if (unifiedSession)
            foreach (var member in GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.Members ?? [])
                if (group.Members.Any(m => m.Assignment.SpeakerId == member.Id))
                    await group.SetDelayAsync(member.Id, EffectiveUnifiedDelay(key, member.Id));
        RaiseUnifiedChanged();
    }
    private void SaveUnifiedSettings(string key, Func<OutputSettings, OutputSettings> update)
    {
        var descriptor = ((IUnifiedOutputBackend)this).GetOutputs().FirstOrDefault(d => d.Key == key)
            ?? throw new InvalidOperationException("播放设备已不可用。");
        if (IsLocalKey(key))
        {
            var id = LocalId(key);
            unifiedLocalSettings[id] = update(unifiedLocalSettings.GetValueOrDefault(id) ?? new(id, descriptor.Name, null, 1000, 25));
            var temporary = UnifiedLocalPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(unifiedLocalSettings.Values.ToArray()));
            File.Move(temporary, UnifiedLocalPath, true);
        }
        else
        {
            var row = networkRows.FirstOrDefault(r => r.SavedDeviceKey == key);
            if (row is null)
            {
                var id = GetNetworkChoices().FirstOrDefault(c => c.Key == key)?.Members.FirstOrDefault()?.Id;
                row = AddOutputRow(false, new(key, descriptor.Name, null, id is null ? 1000 : EffectiveUnifiedDelay(key, id), GetUnifiedVolume(key)));
                SetChoices(row, GetNetworkChoices());
            }
            var next = update(row.ToSettings());
            row.DelayTrim = next.DelayTrim;
            row.Delay.Value = next.DelayMilliseconds;
            row.Volume.Value = next.Volume;
            row.SetMix(next.Mix ?? new([], []));
            SaveProfile();
        }
    }
    async void IUnifiedOutputBackend.EditChannels(string key)
    {
        try
        {
            var saved = UnifiedSettings(key)?.Mix;
            var useDefault = new CheckBox { Content = "默认立体声（多声道自动下混）", IsChecked = saved is null || saved.IsDownmix || saved.Left.Count + saved.Right.Count == 0 };
            var left = new ChannelPicker("左声道");
            var right = new ChannelPicker("右声道");
            left.Set(saved?.Left ?? []); right.Set(saved?.Right ?? []);
            void Toggle() => left.Control.IsEnabled = right.Control.IsEnabled = useDefault.IsChecked != true;
            useDefault.Checked += (_, _) => Toggle(); useDefault.Unchecked += (_, _) => Toggle(); Toggle();
            if (ShowUnifiedOwner is { } show) show();
            else ShowAndActivate();
            var dialogRoot = UnifiedDialogRoot?.Invoke() ?? Root.XamlRoot
                ?? throw new InvalidOperationException("请先打开主窗口后配置声道。");
            var dialog = new ContentDialog
            {
                XamlRoot = dialogRoot, Title = "配置此设备的影院声道", PrimaryButtonText = "保存", CloseButtonText = "取消",
                Content = new StackPanel { Spacing = 12, Children = { useDefault, Pair(left.Control, right.Control),
                    new TextBlock { Text = "普通模式始终播放立体声；影院声道配置会保留。", TextWrapping = TextWrapping.Wrap } } }
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var mix = useDefault.IsChecked == true ? TheaterStereoMix.DefaultStereo : new(left.Get(), right.Get());
            ValidateMix(mix, "此设备");
            SaveUnifiedSettings(key, s => s with { Mix = mix });
            if (unifiedSession && (unifiedMode == UnifiedPlaybackMode.Cinema || unifiedScene is not null)) unifiedRequiresApply = true;
            RaiseUnifiedChanged();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }
}
