using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace MiPlay.Windows.Unified;

/// <summary>One desired output selection, shared by ordinary and cinema playback.</summary>
public sealed class UnifiedOutputsViewModel : UnifiedObservable, IDisposable
{
    private readonly IUnifiedOutputBackend backend;
    private readonly UnifiedOutputPreferences preferences;
    private readonly Action<Action> dispatch;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly Dictionary<string, UnifiedOutputRow> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UnifiedOutputDescriptor> known = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> operations = [];
    private readonly UnifiedOutputGroup online = new("online", "附近的音响", "实时发现的网络音响", true);
    private readonly UnifiedOutputGroup local = new("local", "电脑音频设备", "每个设备可分别设置音量和延迟", true);
    private readonly UnifiedOutputGroup history = new("history", "历史设备", "保留选择和配置；设备上线后可重新连接", false);
    private readonly UnifiedCommand toggleCommand, refreshCommand, applyModeCommand, clearErrorCommand;
    private UnifiedPlaybackMode mode, activeMode;
    private bool showLocalOutputs, disposed;
    private int pendingOperations;
    private long selectionRevision;
    private string error = "";

    public UnifiedOutputsViewModel(IUnifiedOutputBackend backend, string dataDirectory, Action<Action>? dispatch = null)
    {
        this.backend = backend;
        this.dispatch = dispatch ?? (action => action());
        preferences = new(dataDirectory);
        var saved = preferences.Load();
        mode = activeMode = saved.Mode;
        showLocalOutputs = saved.ShowLocalOutputs;
        selected.UnionWith(saved.SelectedKeys);
        foreach (var item in saved.KnownOutputs) known[item.Key] = item;
        toggleCommand = new(() => Track(StartStopAsync()), () => !IsBusy && (IsPlaying || CanStart));
        refreshCommand = new(() => Track(RefreshAsync()), () => !IsBusy);
        applyModeCommand = new(() => Track(ApplyModeAsync()), () => !IsBusy && HasPendingMode);
        clearErrorCommand = new(() => Error = "");
        backend.Changed += OnBackendChanged;
        Reconcile();
    }

    public ObservableCollection<UnifiedOutputGroup> Groups { get; } = [];
    public IReadOnlyCollection<string> SelectedKeys => selected.ToArray();
    public UnifiedPlaybackMode Mode
    {
        get => mode;
        set
        {
            // A rejected view change is restored through PropertyChanged. That restoration
            // must not notify again when a two-way view writes the same value back.
            if (value == mode) return;
            if (disposed || IsBusy || !Enum.IsDefined(value)) { Notify(); return; }
            if (!Set(ref mode, value)) return;
            if (!IsPlaying) activeMode = value;
            Save();
            RefreshPresentation();
        }
    }
    public bool ShowLocalOutputs
    {
        get => showLocalOutputs;
        set
        {
            if (disposed || !Set(ref showLocalOutputs, value)) return;
            Save();
            Reconcile();
        }
    }
    public bool IsPlaying => backend.IsPlaying;
    public bool IsBusy => disposed || pendingOperations != 0 || backend.IsBusy;
    public bool CanStart => !IsBusy && !IsPlaying && rows.Values.Any(row => row.IsSelected && row.IsOnline);
    public bool HasPendingMode => IsPlaying && (mode != activeMode || backend.RequiresApply);
    public string PendingModeHint => HasPendingMode
        ? mode != activeMode
            ? backend.CanSwitchModeInPlace && !backend.RequiresApply
                ? $"应用后平滑切换到{ModeName(mode)}。"
                : $"应用后将切换到{ModeName(mode)}并重新投放，设备选择会保留。"
            : "声道或输出配置已更改。应用后将重新开始，其他设备选择会保留。" : "";
    public string ToggleLabel => IsPlaying ? "停止播放" : "开始播放";
    public string Status => IsBusy ? "正在更新输出…" : HasPendingMode ? $"正在按{ModeName(activeMode)}播放" :
        !string.IsNullOrWhiteSpace(backend.Status) ? backend.Status :
        IsPlaying ? $"正在按{ModeName(activeMode)}播放" : "选择输出设备后开始播放";
    public string Error { get => error; private set { if (Set(ref error, value)) Notify(nameof(HasError)); } }
    public bool HasError => Error.Length != 0;
    public bool IsEmpty => Groups.Count == 0;
    public ICommand ToggleCommand => toggleCommand;
    public ICommand RefreshCommand => refreshCommand;
    public ICommand ApplyModeCommand => applyModeCommand;
    public ICommand ClearErrorCommand => clearErrorCommand;

    public Task StartStopAsync() => RunAsync(async () =>
    {
        if (backend.IsPlaying) await backend.StopAsync();
        else
        {
            if (!HasPlayableSelection()) throw new InvalidOperationException("请先选择一个在线的输出设备。");
            var requestedMode = mode;
            await backend.StartAsync(DesiredSelection(), requestedMode);
            if (backend.IsPlaying) activeMode = requestedMode;
        }
    });

    public Task RefreshAsync() => RunAsync(backend.RefreshAsync);

    public Task ApplyModeAsync() => RunAsync(async () =>
    {
        if (!HasPendingMode) return;
        if (!HasPlayableSelection()) throw new InvalidOperationException("请先选择一个在线的输出设备。");
        var requestedMode = mode;
        var selection = DesiredSelection();
        if (requestedMode == activeMode || backend.RequiresApply ||
            !await backend.TrySwitchModeAsync(selection, requestedMode))
        {
            await backend.StopAsync();
            await backend.StartAsync(selection, requestedMode);
        }
        if (backend.IsPlaying) activeMode = requestedMode;
    });

    /// <summary>Waits for property-triggered operations too; useful during orderly shutdown and validation.</summary>
    public async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (operations) pending = operations.ToArray();
            if (pending.Length == 0) return;
            await Task.WhenAll(pending);
            lock (operations) operations.RemoveWhere(task => task.IsCompleted);
        }
    }

    internal bool CanSelect(UnifiedOutputRow row) => !IsBusy && (row.IsOnline || row.IsSelected);
    internal void Select(UnifiedOutputRow row, bool value)
    {
        if (disposed || row.IsSelected == value || !CanSelect(row)) return;
        if (value) selected.Add(row.Key); else selected.Remove(row.Key);
        row.UpdateSelected(value);
        Save();
        RefreshPresentation();
        if (!backend.IsPlaying) { Reconcile(); return; }
        var revision = ++selectionRevision;
        Track(RunAsync(async () =>
        {
            // Only the latest desired set needs to reach the transport.
            if (revision != selectionRevision) return;
            var desired = DesiredSelection();
            if (desired.Count == 0) await backend.StopAsync();
            else await backend.UpdateSelectionAsync(desired);
        }));
    }

    internal void SetVolume(UnifiedOutputRow row, int value)
    {
        if (disposed) return;
        var revision = row.NextVolumeRevision();
        Track(RunAsync(async () =>
        {
            try { if (revision == row.VolumeRevision) await backend.SetVolumeAsync(row.Key, value); }
            finally { row.CompleteVolume(revision); }
        }, busy: false));
    }

    internal void SetDelay(UnifiedOutputRow row, int value)
    {
        if (disposed) return;
        var revision = row.NextDelayRevision();
        Track(RunAsync(async () =>
        {
            try { if (revision == row.DelayRevision) await backend.SetDelayAsync(row.Key, value); }
            finally { row.CompleteDelay(revision); }
        }, busy: false));
    }

    internal void EditChannels(UnifiedOutputRow row)
    {
        if (disposed || IsBusy || mode != UnifiedPlaybackMode.Cinema) return;
        try { backend.EditChannels(row.Key); }
        catch (Exception ex) { Error = ex.Message; }
    }

    private bool HasPlayableSelection() => rows.Values.Any(row => row.IsSelected && row.IsOnline);
    private List<string> DesiredSelection() => selected.ToList();

    private async Task RunAsync(Func<Task> action, bool refreshRows = true, bool busy = true)
    {
        if (disposed) return;
        if (busy) pendingOperations++;
        RefreshPresentation();
        await operationGate.WaitAsync();
        try
        {
            if (disposed) return;
            Error = "";
            await action();
        }
        catch (Exception ex) { if (!disposed) Error = ex.Message; }
        finally
        {
            operationGate.Release();
            if (busy) pendingOperations--;
            if (!disposed)
            {
                if (!backend.IsPlaying) activeMode = mode;
                if (refreshRows) Reconcile(); else RefreshPresentation();
            }
        }
    }

    private void Track(Task task)
    {
        lock (operations) operations.Add(task);
        _ = task.ContinueWith(_ => { lock (operations) operations.Remove(task); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnBackendChanged() => dispatch(() => { if (!disposed) Reconcile(); });

    private void Reconcile()
    {
        if (disposed) return;
        var available = backend.GetOutputs().Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
            .ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        var changedKnown = false;
        foreach (var item in available.Values)
        {
            // Runtime status is intentionally not restored as evidence of an online device.
            var stored = item with { Online = false, Detail = "", Playing = false, Status = "" };
            if (!known.TryGetValue(item.Key, out var previous) || previous != stored)
            {
                known[item.Key] = stored;
                changedKnown = true;
            }
        }
        foreach (var item in known.Values)
        {
            var descriptor = available.GetValueOrDefault(item.Key) ?? item with { Online = false };
            if (!rows.TryGetValue(item.Key, out var row)) rows[item.Key] = row = new(this, descriptor);
            row.Update(descriptor, selected.Contains(item.Key), backend.GetVolume(item.Key), backend.GetDelay(item.Key));
        }

        ReconcileRows(online.Rows, rows.Values.Where(row => !row.Local && row.IsOnline));
        ReconcileRows(local.Rows, rows.Values.Where(row => row.Local && (showLocalOutputs || row.IsSelected)));
        ReconcileRows(history.Rows, rows.Values.Where(row => !row.Local && !row.IsOnline));
        local.Detail = showLocalOutputs ? "每个设备可分别设置音量和延迟" : "已选的电脑设备仍会显示；取消勾选后隐藏";
        var visibleGroups = new[] { online, local, history }.Where(group => group.Rows.Count > 0).ToArray();
        for (var index = Groups.Count - 1; index >= 0; index--) if (!visibleGroups.Contains(Groups[index])) Groups.RemoveAt(index);
        for (var index = 0; index < visibleGroups.Length; index++)
        {
            var existing = Groups.IndexOf(visibleGroups[index]);
            if (existing < 0) Groups.Insert(index, visibleGroups[index]);
            else if (existing != index) Groups.Move(existing, index);
        }
        if (changedKnown) Save();
        RefreshPresentation();
    }

    private static void ReconcileRows(ObservableCollection<UnifiedOutputRow> collection, IEnumerable<UnifiedOutputRow> desired)
    {
        var wanted = desired.ToArray();
        for (var index = collection.Count - 1; index >= 0; index--) if (!wanted.Contains(collection[index])) collection.RemoveAt(index);
        // Keep an existing group in discovery order; a scan never clears selection or replaces rows.
        foreach (var row in wanted) if (!collection.Contains(row)) collection.Add(row);
    }

    private void Save()
    {
        var failure = preferences.Save(new(mode, showLocalOutputs, selected.ToArray(), known.Values.ToArray()));
        if (failure is not null) Error = failure;
    }

    private void RefreshPresentation()
    {
        foreach (var row in rows.Values) row.Refresh(backend.GetChannelSummary(row.Key, mode));
        foreach (var name in new[] { nameof(IsPlaying), nameof(IsBusy), nameof(CanStart), nameof(HasPendingMode),
                     nameof(PendingModeHint), nameof(ToggleLabel), nameof(Status), nameof(IsEmpty), nameof(SelectedKeys) }) Notify(name);
        toggleCommand.Refresh(); refreshCommand.Refresh(); applyModeCommand.Refresh();
    }
    private static string ModeName(UnifiedPlaybackMode value) => value == UnifiedPlaybackMode.Cinema ? "影院模式" : "普通模式";

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        backend.Changed -= OnBackendChanged;
        RefreshPresentation();
    }
}

public sealed class UnifiedOutputGroup(string key, string title, string detail, bool expanded) : UnifiedObservable
{
    private bool isExpanded = expanded;
    private string groupDetail = detail;
    public string Key { get; } = key;
    public string Title { get; } = title;
    public string Detail { get => groupDetail; internal set => Set(ref groupDetail, value); }
    public bool IsExpanded { get => isExpanded; set => Set(ref isExpanded, value); }
    public ObservableCollection<UnifiedOutputRow> Rows { get; } = [];
}

public sealed class UnifiedOutputRow : UnifiedObservable
{
    private readonly UnifiedOutputsViewModel owner;
    private readonly UnifiedCommand editChannelsCommand;
    private UnifiedOutputDescriptor descriptor;
    private bool selected;
    private double volume = 25, delay = 1000;
    private string channelSummary = "立体声";
    internal UnifiedOutputRow(UnifiedOutputsViewModel owner, UnifiedOutputDescriptor descriptor)
    {
        this.owner = owner;
        this.descriptor = descriptor;
        editChannelsCommand = new(() => owner.EditChannels(this), () => CanEditChannels);
    }
    public string Key => descriptor.Key;
    public string Name => descriptor.Name;
    public string OptionsLabel => $"调整 {Name} 的音量、延迟与声道";
    public string Detail => descriptor.Local ? "" : descriptor.Detail.Length != 0 ? descriptor.Detail :
        descriptor.StereoPair ? "立体声组合" : "";
    public bool HasDetail => Detail.Length != 0;
    public bool Local => descriptor.Local;
    public bool IsOnline => descriptor.Online;
    public bool IsSelected { get => selected; set => owner.Select(this, value); }
    public bool CanSelect => owner.CanSelect(this);
    public bool CanAdjust => !owner.IsBusy;
    public string StateText => descriptor.Status.Length != 0 ? descriptor.Status :
        !IsOnline ? IsSelected ? "等待上线 · 已保留选择" : "离线 · 保留上次设置" :
        descriptor.Playing ? "正在播放" : IsSelected ? "已选择" : "在线";
    public bool ShowState => !IsOnline || descriptor.Playing || descriptor.Status.Length != 0;
    public double Volume
    {
        get => volume;
        set
        {
            if (!double.IsFinite(value)) return;
            var clamped = Math.Clamp((int)Math.Round(value), 0, 100);
            if (Set(ref volume, clamped))
            {
                Notify(nameof(VolumeText));
                Notify(nameof(OutputSummary));
                owner.SetVolume(this, clamped);
            }
        }
    }
    public double Delay
    {
        get => delay;
        set
        {
            if (!double.IsFinite(value)) return;
            var clamped = Math.Clamp((int)Math.Round(value), 0, 2000);
            if (Set(ref delay, clamped))
            {
                Notify(nameof(DelayText));
                Notify(nameof(OutputSummary));
                owner.SetDelay(this, clamped);
            }
        }
    }
    public string DelayText => $"{delay:0} ms";
    public string VolumeText => $"{volume:0}%";
    public string OutputSummary => $"音量 {VolumeText} · 延迟 {DelayText}";
    public string ChannelSummary => channelSummary;
    public bool IsCinemaMode => owner.Mode == UnifiedPlaybackMode.Cinema;
    public bool CanEditChannels => IsCinemaMode && !owner.IsBusy;
    public ICommand EditChannelsCommand => editChannelsCommand;
    internal long VolumeRevision { get; private set; }
    internal long DelayRevision { get; private set; }
    private bool pendingVolume, pendingDelay;
    internal long NextVolumeRevision() { pendingVolume = true; return ++VolumeRevision; }
    internal long NextDelayRevision() { pendingDelay = true; return ++DelayRevision; }
    internal void CompleteVolume(long revision) { if (VolumeRevision == revision) pendingVolume = false; }
    internal void CompleteDelay(long revision) { if (DelayRevision == revision) pendingDelay = false; }
    internal void UpdateSelected(bool value) { selected = value; Notify(nameof(IsSelected)); }
    internal void Update(UnifiedOutputDescriptor item, bool isSelected, int newVolume, int newDelay)
    {
        descriptor = item;
        selected = isSelected;
        // Discovery cannot overwrite a value the user is in the process of applying.
        if (!pendingVolume) volume = Math.Clamp(newVolume, 0, 100);
        if (!pendingDelay) delay = Math.Clamp(newDelay, 0, 2000);
        foreach (var name in new[] { nameof(Name), nameof(OptionsLabel), nameof(Detail), nameof(HasDetail),
                     nameof(Local), nameof(IsOnline), nameof(IsSelected), nameof(Volume), nameof(VolumeText), nameof(Delay), nameof(DelayText), nameof(OutputSummary) }) Notify(name);
    }
    internal void Refresh(string summary)
    {
        channelSummary = summary;
        foreach (var name in new[] { nameof(CanSelect), nameof(CanAdjust), nameof(IsCinemaMode), nameof(CanEditChannels), nameof(StateText), nameof(ShowState), nameof(ChannelSummary) }) Notify(name);
        editChannelsCommand.Refresh();
    }
}

public abstract class UnifiedObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Notify(name); return true;
    }
    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

internal sealed class UnifiedCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
