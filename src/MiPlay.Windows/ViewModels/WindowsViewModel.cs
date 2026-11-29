using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using DLNACast.Core.Models;
using Microsoft.UI.Dispatching;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows.ViewModels;

/// <summary>WinUI presentation state; device discovery and all casting remain in DesktopController.</summary>
public sealed partial class WindowsViewModel : ObservableModel, IAsyncDisposable
{
    private static readonly AudioSourceItem SystemMix = new("system-mix", "系统声音");
    private readonly DesktopController controller;
    private readonly DispatcherQueue dispatcher;
    private readonly object operationsGate = new();
    private readonly HashSet<Task> operations = [];
    private readonly RelayCommand refreshCommand, stopCommand, exportCommand, clearErrorCommand;
    private volatile bool disposed;
    private long revision = -1;
    private int working;
    private bool scanning, synchronizedPlayback = true, muteLocalOutput, supportsLocalMute, theaterActive;
    private bool canChangeAudioSource, refreshingAudioSources;
    private AudioSourceItem selectedAudioSource = SystemMix;
    private int audioQualityIndex;
    private long qualityRequest, modeRequest, muteRequest;
    private int? requestedQuality;
    private bool? requestedMode;
    private bool? requestedMute;
    private string discoveryHint = "正在查找附近音箱…", errorText = "", diagnosticPath = "";
    private string audioDiagnosticsText = AudioDiagnosticsDisplay.NoActivePlayback;

    public WindowsViewModel(DesktopController controller, DispatcherQueue dispatcher)
    {
        this.controller = controller;
        this.dispatcher = dispatcher;
        refreshCommand = new(() => _ = RunAsync(controller.RefreshAsync), () => !disposed && !Scanning);
        stopCommand = new(() => _ = StopAsync(), () => !disposed && (theaterActive || Items.Any(i => i.Selected)));
        exportCommand = new(() => _ = RunAsync(async () =>
        {
            var path = await Task.Run(controller.Export).ConfigureAwait(false);
            Post(() => DiagnosticPath = path);
        }), () => !disposed);
        clearErrorCommand = new(() => ErrorText = "");
        saveAudioRouteCommand = new(() => _ = SaveAudioRouteAsync(), () => CanSaveAudioRoute);
        controller.Changed += OnChanged;
        Apply(controller.Snapshot);
    }

    public ObservableCollection<SpeakerItemViewModel> Items { get; } = [];
    public ObservableCollection<AudioSourceItem> AudioSources { get; } = [SystemMix];
    public bool CanChangeAudioSource => canChangeAudioSource;
    public AudioSourceItem SelectedAudioSource
    {
        get => selectedAudioSource;
        set
        {
            if (disposed || !CanChangeAudioSource || value is null || value == selectedAudioSource) return;
            try { controller.SetAudioSource(value == SystemMix ? null : value); }
            catch (InvalidOperationException e) { ErrorText = e.Message; Notify(); }
        }
    }
    public string AudioSourceHint => savedAudioRoute.Mode == DesktopAudioRouteMode.Virtual
        ? "虚拟声卡模式使用系统声音。要投放单个应用，请在设置中选择直接采集。"
        : CanChangeAudioSource
        ? "先让应用播放声音，再展开列表查找。"
        : "停止全部投放后可更换音频来源。";
    public string[] AudioQualities { get; } = ["256 kbps · 标准", "320 kbps · 高音质", "512 kbps · 实验性"];
    public ICommand RefreshCommand => refreshCommand;
    public ICommand StopCommand => stopCommand;
    public ICommand ExportCommand => exportCommand;
    public ICommand ClearErrorCommand => clearErrorCommand;
    public bool IsEmpty => Items.Count == 0;
    public bool IsWorking => working > 0;
    public bool Scanning { get => scanning; private set => Set(ref scanning, value); }
    public string DiscoveryHint { get => discoveryHint; private set => Set(ref discoveryHint, value); }
    public string ErrorText
    {
        get => errorText;
        private set { if (Set(ref errorText, value)) Notify(nameof(HasError)); }
    }
    public bool HasError => ErrorText.Length != 0;
    public string DiagnosticPath { get => diagnosticPath; private set => Set(ref diagnosticPath, value); }
    public string AudioDiagnosticsText => audioDiagnosticsText;
    public bool SupportsLocalMute => supportsLocalMute;
    public bool CanMuteLocalOutput => SupportsLocalMute && SelectedAudioSource.ProcessId is null &&
        (savedAudioRoute.Mode == DesktopAudioRouteMode.Direct || canChangeAudioRoute);
    public string LocalOutputHint => SelectedAudioSource.ProcessId is not null
        ? "仅音箱播放适用于系统声音。投放单个应用时，应用在电脑上照常出声。"
        : savedAudioRoute.Mode == DesktopAudioRouteMode.Virtual
        ? CanMuteLocalOutput
            ? "下次投放时，仅音箱播放会关闭电脑上的本地监听。"
            : "虚拟音频设备正在使用，停止全部投放后可调整本地监听。"
        : SupportsLocalMute
        ? "投放期间静音当前电脑输出，停止全部投放后恢复原有静音状态。不修改系统音量。"
        : "当前音频输出不支持仅音箱播放，电脑将同时出声。";
    public bool MuteLocalOutput
    {
        get => muteLocalOutput;
        set
        {
            if (disposed || !CanMuteLocalOutput || value == muteLocalOutput) return;
            requestedMute = value;
            var request = ++muteRequest;
            Set(ref muteLocalOutput, value);
            _ = RunAsync(async () =>
            {
                try { await controller.SetMutedAsync(value).ConfigureAwait(false); }
                finally { Post(() => { if (muteRequest == request) requestedMute = null; RefreshSnapshot(); }); }
            });
        }
    }
    public string StatusText
    {
        get
        {
            var count = Items.Sum(i => i.SelectedMemberCount);
            return CinemaPlaying ? "正在使用家庭影院" : count > 0 ? $"正在投放到 {count} 台音箱" : "选择音箱，开始投放";
        }
    }

    public int AudioQualityIndex
    {
        get => audioQualityIndex;
        set
        {
            if (disposed || value is < 0 or > 2 || value == audioQualityIndex) return;
            requestedQuality = value;
            var request = ++qualityRequest;
            Set(ref audioQualityIndex, value);
            _ = RunAsync(async () =>
            {
                try
                {
                    if (theaterActive && StopTheater is { } stop) await stop();
                    await controller.SetAudioBitRateAsync(new[] { 256000, 320000, 512000 }[value]).ConfigureAwait(false);
                }
                finally { Post(() => { if (qualityRequest == request) requestedQuality = null; RefreshSnapshot(); }); }
            });
        }
    }

    public bool SynchronizedPlayback
    {
        get => synchronizedPlayback;
        set
        {
            if (disposed || value == synchronizedPlayback) return;
            requestedMode = value;
            var request = ++modeRequest;
            Set(ref synchronizedPlayback, value);
            _ = RunAsync(async () =>
            {
                try
                {
                    if (theaterActive && StopTheater is { } stop) await stop();
                    await controller.SetSynchronizedPlaybackAsync(value).ConfigureAwait(false);
                }
                finally { Post(() => { if (modeRequest == request) requestedMode = null; RefreshSnapshot(); }); }
            });
        }
    }

    public void StartDiscovery()
    {
        if (!disposed) controller.StartDiscovery();
    }

    internal Func<Task>? StopTheater { get; set; }
    internal Func<Task<bool>>? LeaveCinema { get; set; }
    internal bool CinemaPlaying { get; private set; }
    internal bool ReservedForSynchronization => theaterActive && !CinemaPlaying;
    internal HashSet<string> CinemaDevices { get; private set; } = [];
    internal void UpdateCinemaState(bool playing, IEnumerable<string> devices)
    {
        if (playing == CinemaPlaying && CinemaDevices.SetEquals(devices)) return;
        CinemaPlaying = playing;
        CinemaDevices = devices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Notify(nameof(StatusText));
        foreach (var item in Items) item.RefreshPlaybackAction();
    }
    internal Task StopOrdinaryAsync() => controller.StopAllAsync();
    public Task StopAsync() => RunAsync(async () =>
    {
        try { if (StopTheater is { } stop) await stop(); }
        finally { await controller.StopAllAsync(); }
    });

    public async Task RefreshAudioSourcesAsync()
    {
        if (disposed || refreshingAudioSources) return;
        refreshingAudioSources = true;
        try
        {
            var applications = await Task.Run(controller.GetAudioApplications);
            if (disposed) return;

            // Keep the chosen app when it pauses. Match by process lifetime so a
            // reused PID never replaces the selected item with a different app.
            var selected = SelectedAudioSource;
            var available = applications.Where(item => item.ProcessId != selected.ProcessId ||
                item.ProcessStartedAt != selected.ProcessStartedAt).ToList();
            if (selected != SystemMix) available.Insert(0, selected);
            available.Insert(0, SystemMix);
            foreach (var removed in AudioSources.Where(item => !available.Contains(item)).ToArray())
                AudioSources.Remove(removed);
            foreach (var added in available.Where(item => !AudioSources.Contains(item)))
                AudioSources.Add(added);
        }
        catch (Exception e) { if (!disposed) ErrorText = $"无法刷新音频来源：{e.Message}"; }
        finally { refreshingAudioSources = false; }
    }

    private void OnChanged(object? sender, DesktopSnapshot snapshot) => Post(() => Apply(snapshot));

    private void Apply(DesktopSnapshot snapshot)
    {
        if (disposed || snapshot.Revision < revision) return;
        revision = snapshot.Revision;
        Set(ref audioDiagnosticsText, AudioDiagnosticsDisplay.Format(snapshot), nameof(AudioDiagnosticsText));
        // Update backing fields, never the command-producing two-way binding setters.
        Set(ref audioQualityIndex, requestedQuality ?? (snapshot.AudioBitRate switch { 320000 => 1, 512000 => 2, _ => 0 }), nameof(AudioQualityIndex));
        Set(ref synchronizedPlayback, requestedMode ?? snapshot.SynchronizedPlayback, nameof(SynchronizedPlayback));
        Set(ref muteLocalOutput, requestedMute ?? snapshot.MuteLocalOutput, nameof(MuteLocalOutput));
        var sourceChanged = Set(ref selectedAudioSource, snapshot.AudioSource ?? SystemMix, nameof(SelectedAudioSource));
        var muteSupportChanged = Set(ref supportsLocalMute, snapshot.SupportsLocalMute, nameof(SupportsLocalMute));
        if (sourceChanged || muteSupportChanged)
        {
            Notify(nameof(CanMuteLocalOutput));
            Notify(nameof(LocalOutputHint));
        }
        if (Set(ref canChangeAudioSource, snapshot.CanChangeAudioSource, nameof(CanChangeAudioSource)))
            Notify(nameof(AudioSourceHint));
        ApplyAudioRoute(snapshot);
        Scanning = snapshot.Scanning;
        DiscoveryHint = snapshot.DiscoveryMessage;
        ApplySourceRouting(snapshot);

        var wasEmpty = IsEmpty;
        var previousStatus = StatusText;
        var reservationChanged = theaterActive != snapshot.TheaterActive;
        theaterActive = snapshot.TheaterActive;
        var grouped = new List<(string Key, SpeakerCard[] Cards)>();
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in snapshot.Speakers)
        {
            if (string.IsNullOrWhiteSpace(card.GroupId)) grouped.Add(($"speaker:{card.Id}", [card]));
            else if (seenGroups.Add(card.GroupId))
                grouped.Add(($"group:{card.GroupId}", snapshot.Speakers.Where(c => c.GroupId == card.GroupId).ToArray()));
        }
        var keep = grouped.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in Items.Where(i => !keep.Contains(i.Key)).ToArray())
        {
            Items.Remove(removed);
            _ = removed.DisposeAsync();
        }
        foreach (var (key, cards) in grouped)
        {
            var item = Items.FirstOrDefault(i => i.Key == key);
            if (item is null) { item = new(this, controller, key); Items.Add(item); }
            item.Update(cards);
            if (reservationChanged) item.RefreshPlaybackAction();
        }
        if (wasEmpty != IsEmpty) Notify(nameof(IsEmpty));
        if (previousStatus != StatusText) Notify(nameof(StatusText));
        refreshCommand.Refresh(); stopCommand.Refresh();
    }

    internal void Post(Action action)
    {
        if (disposed) return;
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => { if (!disposed) action(); });
    }

    internal void RefreshSnapshot()
    {
        if (!disposed) Apply(controller.Snapshot);
    }

    internal Task RunAsync(Func<Task> action)
    {
        if (disposed) return Task.CompletedTask;
        Post(() => { working++; Notify(nameof(IsWorking)); });
        var task = ExecuteAsync(action);
        lock (operationsGate) operations.Add(task);
        _ = task.ContinueWith(completed => { lock (operationsGate) operations.Remove(completed); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Post(() => ErrorText = exception.Message); }
        finally
        {
            Post(() =>
            {
                working = Math.Max(0, working - 1); Notify(nameof(IsWorking));
                RefreshSnapshot();
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        controller.Changed -= OnChanged;
        var pendingItems = Items.Select(i => i.DisposeAsync().AsTask()).ToArray();
        // Controller disposal cancels a connection currently being established.
        // Do not wait for user commands before requesting that cancellation.
        try { await controller.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            await Task.WhenAll(pendingItems).ConfigureAwait(false);
            Task[] pending; lock (operationsGate) pending = operations.ToArray();
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }
}

public sealed class SpeakerItemViewModel : ObservableModel, IAsyncDisposable
{
    private readonly WindowsViewModel owner;
    private readonly DesktopController controller;
    private readonly RelayCommand toggleCommand, recoverCommand;
    private readonly LatestValueSender volumeSender, delaySender;
    private SpeakerCard[] cards = [];
    private double volume = 30, delay = 1000;
    private string publishedVolumeLabel = "—", publishedDelayLabel = "1000 ms";
    private bool disposed;

    internal SpeakerItemViewModel(WindowsViewModel owner, DesktopController controller, string key)
    {
        this.owner = owner; this.controller = controller; Key = key;
        toggleCommand = new(() => _ = owner.RunAsync(() => SelectAsync(!Selected)), () => CanToggle);
        recoverCommand = new(() => _ = owner.RunAsync(() => SelectAsync(true)), () => CanRecover);
        volumeSender = new(180, value => owner.RunAsync(() => IsGroup
            ? controller.SetGroupVolumeAsync(GroupId, value) : controller.SetVolumeAsync(cards[0].Id, value)),
            () => owner.Post(owner.RefreshSnapshot));
        delaySender = new(120, value => owner.RunAsync(() => IsGroup
            ? controller.SetGroupDelayAsync(GroupId, value) : controller.SetDelayAsync(cards[0].Id, value)),
            () => owner.Post(owner.RefreshSnapshot));
        FastCommand = new RelayCommand(() => Delay = 200, () => CanAdjustDelay);
        BalancedCommand = new RelayCommand(() => Delay = 500, () => CanAdjustDelay);
        StableCommand = new RelayCommand(() => Delay = 1000, () => CanAdjustDelay);
    }

    public string Key { get; }
    private string GroupId => cards.FirstOrDefault()?.GroupId ?? "";
    public bool IsGroup => !string.IsNullOrWhiteSpace(GroupId);
    public string Name => IsGroup
        ? cards.Select(c => c.GroupName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "立体声组合"
        : cards.FirstOrDefault()?.Name ?? "音箱";
    public string Detail => IsGroup ? "立体声组合 · 左右声道" : cards.FirstOrDefault()?.Model ?? "";
    public bool Selected => cards.Any(c => c.Selected);
    public int SelectedMemberCount => cards.Count(c => c.Selected);
    public bool Online => cards.Any(c => c.Online);
    private bool CompleteGroup => cards.Length == 2 && cards.Any(c => c.Channel == "left") && cards.Any(c => c.Channel == "right");
    private bool AllAvailable => IsGroup ? CompleteGroup && cards.All(c => c.Online) : Online;
    public bool HasMissingMembers => IsGroup && (!AllAvailable || (Selected && cards.Any(c => !c.Selected)));
    public bool CanToggle => !disposed && !owner.ReservedForSynchronization && (Selected || AllAvailable);
    public bool CanRecover => !disposed && IsGroup && Selected && AllAvailable && cards.Any(c => !c.Selected);
    public bool HasControls => Selected;
    public bool CanAdjustVolume => !disposed && cards.Any(c => c.Selected && c.State == "Casting");
    public bool CanAdjustDelay => !disposed && cards.Length > 0;
    public bool IsError => cards.Any(c => c.State == "Error");
    public string SelectionLabel => Selected ? "停止投放" : !AllAvailable ? "等待音箱上线" :
        owner.CinemaPlaying ? "切换为单独投放" : "开始投放";
    public string StateText
    {
        get
        {
            if (cards.Length == 0) return "等待发现音箱";
            if (owner.CinemaPlaying && owner.CinemaDevices.Contains(Key)) return "家庭影院使用中";
            if (Selected)
            {
                if (IsGroup && HasMissingMembers) return "部分成员正在投放 · 等待补连";
                if (cards.Any(c => c.Selected && c.State == "Connecting")) return "正在连接…";
                if (cards.Any(c => c.Selected && c.State == "Reconnecting")) return "正在重新连接…";
                if (cards.Any(c => c.Selected && c.State == "Stopping")) return "正在停止…";
                return cards.FirstOrDefault(c => c.Selected && !string.IsNullOrWhiteSpace(c.Message))?.Message ?? "正在投放";
            }
            if (IsError) return cards.First(c => c.State == "Error").Message;
            if (!AllAvailable) return IsGroup ? "等待左右音箱上线 · 保留上次设置" : "离线 · 保留上次设置";
            if (owner.CinemaPlaying) return "未参与家庭影院";
            return "点选开始投放";
        }
    }
    public string MembersHint => IsGroup ? string.Join("\n", cards.OrderBy(c => c.Channel == "left" ? 0 : 1)
        .Select(c => $"{(c.Channel == "left" ? "左" : c.Channel == "right" ? "右" : "成员")} · {c.Name} · {(c.Selected ? c.Message : c.Online ? "在线，未投放" : "离线")}")) : "";

    public double Volume
    {
        get => volume;
        set
        {
            var next = Math.Round(Math.Clamp(value, 0, 100));
            if (disposed || cards.Length == 0 || !Set(ref volume, next)) return;
            volumeSender.Schedule((int)next);
            PublishLabels();
        }
    }
    private int? AgreedVolume => cards.Length > 0 && cards[0].Volume is { } first && cards.All(c => c.Volume == first) ? first : null;
    public string VolumeLabel => volumeSender.IsPending ? $"{volume:0}%" : AgreedVolume is { } value ? $"{value}%" : "—";
    public double Delay
    {
        get => delay;
        set
        {
            var next = Math.Round(Math.Clamp(value, 0, 2000) / 10) * 10;
            if (disposed || cards.Length == 0 || !Set(ref delay, next)) return;
            delaySender.Schedule((int)next);
            PublishLabels();
        }
    }
    public string DelayLabel => delaySender.IsPending || cards.All(c => c.DelayMilliseconds == (int)delay) ? $"{delay:0} ms" : "各成员不同";
    public ICommand ToggleCommand => toggleCommand;
    public ICommand RecoverCommand => recoverCommand;
    public ICommand FastCommand { get; }
    public ICommand BalancedCommand { get; }
    public ICommand StableCommand { get; }

    internal void RefreshPlaybackAction()
    {
        Notify(nameof(CanToggle)); Notify(nameof(SelectionLabel)); Notify(nameof(StateText));
        toggleCommand.Refresh();
    }

    private async Task SelectAsync(bool selected)
    {
        if (selected && owner.CinemaPlaying && (owner.LeaveCinema is null || !await owner.LeaveCinema())) return;
        if (IsGroup) await controller.SetGroupSelectedAsync(GroupId, selected);
        else await controller.SetSelectedAsync(cards[0].Id, selected);
    }

    internal void Update(SpeakerCard[] next)
    {
        if (disposed) return;
        var changed = !cards.SequenceEqual(next);
        cards = next;
        // Receiver acknowledgements may lag the gesture. Keep its latest target until sent.
        if (!volumeSender.IsPending)
            Set(ref volume, AgreedVolume ?? cards.Where(c => c.Volume.HasValue).Select(c => c.Volume!.Value).DefaultIfEmpty(30).Min(), nameof(Volume));
        if (!delaySender.IsPending)
            Set(ref delay, cards.Select(c => c.DelayMilliseconds).DefaultIfEmpty(1000).Min(), nameof(Delay));
        if (changed)
        {
            foreach (var property in new[] { nameof(Name), nameof(Detail), nameof(IsGroup), nameof(Selected), nameof(Online),
                nameof(HasMissingMembers), nameof(CanToggle), nameof(CanRecover), nameof(HasControls), nameof(CanAdjustVolume),
                nameof(CanAdjustDelay), nameof(IsError), nameof(SelectionLabel), nameof(StateText), nameof(MembersHint) }) Notify(property);
            toggleCommand.Refresh(); recoverCommand.Refresh();
            ((RelayCommand)FastCommand).Refresh(); ((RelayCommand)BalancedCommand).Refresh(); ((RelayCommand)StableCommand).Refresh();
        }
        PublishLabels();
    }

    private void PublishLabels()
    {
        if (publishedVolumeLabel != VolumeLabel) { publishedVolumeLabel = VolumeLabel; Notify(nameof(VolumeLabel)); }
        if (publishedDelayLabel != DelayLabel) { publishedDelayLabel = DelayLabel; Notify(nameof(DelayLabel)); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await Task.WhenAll(volumeSender.DisposeAsync().AsTask(), delaySender.DisposeAsync().AsTask()).ConfigureAwait(false);
    }
}

/// <summary>Serializes slider sends and retains only the newest target while a previous send awaits acknowledgement.</summary>
internal sealed class LatestValueSender(int intervalMilliseconds, Func<int, Task> send, Action completed) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private Task worker = Task.CompletedTask;
    private bool running, disposed;
    private long revision;
    private int latest;

    internal bool IsPending { get { lock (gate) return running; } }

    internal void Schedule(int value)
    {
        lock (gate)
        {
            if (disposed) return;
            latest = value; revision++;
            if (running) return;
            running = true;
            worker = Task.Run(PumpAsync);
        }
    }

    private async Task PumpAsync()
    {
        var finishedNormally = false;
        try
        {
            while (true)
            {
                await Task.Delay(intervalMilliseconds, lifetime.Token).ConfigureAwait(false);
                long expected;
                int value;
                lock (gate)
                {
                    if (disposed) return;
                    expected = revision; value = latest;
                }
                await send(value).ConfigureAwait(false);
                lock (gate)
                {
                    if (revision != expected) continue;
                    running = false;
                    finishedNormally = true;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            // A new gesture can start a new worker after the normal stop above.
            // Do not clear that worker's pending flag from this worker's finally.
            if (!finishedNormally) lock (gate) running = false;
            completed();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task pending;
        lock (gate)
        {
            if (disposed) return;
            disposed = true; lifetime.Cancel(); pending = worker;
        }
        try { await pending.ConfigureAwait(false); }
        finally { lifetime.Dispose(); }
    }
}

public abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Notify(property); return true;
    }
}

internal sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    private bool? lastEnabled;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    public void Refresh()
    {
        var enabled = CanExecute(null);
        if (lastEnabled == enabled) return;
        lastEnabled = enabled; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
