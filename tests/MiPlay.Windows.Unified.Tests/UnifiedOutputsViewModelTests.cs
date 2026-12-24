using MiPlay.Windows.Unified;

namespace MiPlay.Windows.Unified.Tests;

public sealed class UnifiedOutputsViewModelTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "MiPlayUnifiedTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SelectionIsSavedButNeverAutoplaysAcrossStartupOrModeChange()
    {
        var backend = Backend(Network("a"));
        using (var vm = Create(backend))
        {
            Find(vm, "a").IsSelected = true;
            vm.Mode = UnifiedPlaybackMode.Cinema;
            await vm.WaitForIdleAsync();
            Assert.Empty(backend.Starts);
            Assert.Empty(backend.Updates);
        }
        using var restored = Create(backend);
        Assert.True(Find(restored, "a").IsSelected);
        Assert.Equal(UnifiedPlaybackMode.Cinema, restored.Mode);
        Assert.False(restored.IsPlaying);
        Assert.Empty(backend.Starts);
        await restored.StartStopAsync();
        Assert.Equal((UnifiedPlaybackMode.Cinema, "a"), Assert.Single(backend.Starts));
    }

    [Fact]
    public void GroupsPrioritizeLiveThenLocalAndKeepHistoryCollapsed()
    {
        var backend = Backend(Network("old", false), Local("local"), Network("a"));
        using var vm = Create(backend);
        Assert.Equal(new[] { "online", "history" }, vm.Groups.Select(group => group.Key));
        Assert.False(vm.Groups.Single(group => group.Key == "history").IsExpanded);
        vm.ShowLocalOutputs = true;
        Assert.Equal(new[] { "online", "local", "history" }, vm.Groups.Select(group => group.Key));
        Assert.Equal("a", Assert.Single(vm.Groups[0].Rows).Key);
    }

    [Fact]
    public async Task RefreshReusesRowAndSelectionWhileMovingOfflineToHistory()
    {
        var backend = Backend(Network("a"), Network("b"));
        using var vm = Create(backend);
        var a = Find(vm, "a");
        a.IsSelected = true;
        backend.Outputs = [Network("b"), Network("a") with { Name = "Renamed", Online = false }];
        await vm.RefreshAsync();
        Assert.Same(a, Find(vm, "a"));
        Assert.Equal("Renamed", a.Name);
        Assert.True(a.IsSelected);
        Assert.True(a.CanSelect); // A missing selected device can still be unchecked.
        Assert.Contains("等待上线", a.StateText);
        Assert.Equal("a", Assert.Single(vm.Groups.Single(group => group.Key == "history").Rows).Key);
        a.IsSelected = false;
        Assert.False(a.CanSelect);
    }

    [Fact]
    public async Task BackendRemovalPreservesKnownIdentityAndDesiredSelection()
    {
        var backend = Backend(Network("a"));
        using var vm = Create(backend);
        var row = Find(vm, "a");
        row.IsSelected = true;
        backend.Outputs = [];
        await vm.RefreshAsync();
        Assert.Same(row, Find(vm, "a"));
        Assert.True(row.IsSelected);
        Assert.False(row.IsOnline);
        Assert.False(vm.CanStart);
    }

    [Fact]
    public async Task EndpointKeyCasingAndDiscoveryOrderDoNotReplaceOrReorderRows()
    {
        var backend = Backend(Network("endpoint-A"), Network("endpoint-B"));
        using var vm = Create(backend);
        var row = Find(vm, "endpoint-A");
        row.IsSelected = true;
        backend.Outputs = [Network("endpoint-B"), Network("ENDPOINT-A")];
        await vm.RefreshAsync();
        Assert.Same(row, vm.Groups[0].Rows[0]);
        Assert.True(row.IsSelected);
        Assert.Equal(2, vm.Groups[0].Rows.Count);
    }

    [Fact]
    public async Task StartIncludesOfflineDesiredKeysSoBackendCanReconnect()
    {
        var backend = Backend(Network("a"), Network("missing", false));
        using var vm = Create(backend);
        Find(vm, "a").IsSelected = true;
        // Select it online first, then make it unavailable.
        backend.Outputs[1] = Network("missing"); backend.Signal();
        Find(vm, "missing").IsSelected = true;
        backend.Outputs[1] = Network("missing", false); backend.Signal();
        await vm.StartStopAsync();
        Assert.Equal("a,missing", Assert.Single(backend.Starts).Keys);
        Assert.True(Find(vm, "missing").IsSelected);
    }

    [Fact]
    public async Task LiveSelectionAddsAndRemovesWithoutRestartingOtherOutputs()
    {
        var backend = Backend(Network("a"), Network("b"));
        using var vm = Create(backend);
        Find(vm, "a").IsSelected = true;
        await vm.StartStopAsync();
        Find(vm, "b").IsSelected = true;
        await vm.WaitForIdleAsync();
        Find(vm, "a").IsSelected = false;
        await vm.WaitForIdleAsync();
        Assert.Equal(new[] { "a,b", "b" }, backend.Updates);
        Assert.Single(backend.Starts);
        Assert.Equal(0, backend.Stops);
        Find(vm, "b").IsSelected = false;
        await vm.WaitForIdleAsync();
        Assert.Equal(1, backend.Stops);
        Assert.False(vm.IsPlaying);
    }

    [Fact]
    public async Task ModeChangeKeepsSelectionAndPlaybackUntilExplicitApply()
    {
        var backend = Backend(Network("a"));
        using var vm = Create(backend);
        Find(vm, "a").IsSelected = true;
        await vm.StartStopAsync();
        vm.Mode = UnifiedPlaybackMode.Cinema;
        Assert.True(vm.HasPendingMode);
        Assert.Equal("正在按普通模式播放", vm.Status);
        Assert.Contains("切换到影院模式", vm.PendingModeHint);
        Assert.DoesNotContain(vm.Status, vm.PendingModeHint);
        Assert.True(Find(vm, "a").IsSelected);
        Assert.Equal("影院配置", Find(vm, "a").ChannelSummary);
        Assert.Single(backend.Starts);
        Assert.Equal(0, backend.Stops);
        await vm.ApplyModeAsync();
        Assert.Equal(1, backend.Stops);
        Assert.Equal(2, backend.Starts.Count);
        Assert.Equal(UnifiedPlaybackMode.Cinema, backend.Starts.Last().Mode);
        Assert.False(vm.HasPendingMode);
    }

    [Fact]
    public async Task CompatibleModeChangesApplyToTheExistingPlaybackAndPreserveAllSelectedOutputs()
    {
        var backend = Backend(Network("pair") with { StereoPair = true }, Local("monitor"));
        backend.CanSwitchModeInPlace = true;
        using var vm = Create(backend);
        vm.ShowLocalOutputs = true;
        var pair = Find(vm, "pair");
        var monitor = Find(vm, "monitor");
        pair.IsSelected = monitor.IsSelected = true;
        await vm.StartStopAsync();

        vm.Mode = UnifiedPlaybackMode.Cinema;
        Assert.True(vm.HasPendingMode);
        Assert.Empty(backend.ModeSwitches);
        await vm.ApplyModeAsync();
        Assert.True(vm.IsPlaying);
        Assert.Equal("正在按影院模式播放", vm.Status);
        Assert.False(vm.HasPendingMode);

        vm.Mode = UnifiedPlaybackMode.Standard;
        await vm.ApplyModeAsync();
        Assert.False(vm.HasPendingMode);
        Assert.True(vm.IsPlaying);
        Assert.Equal("正在按普通模式播放", vm.Status);
        Assert.Equal((UnifiedPlaybackMode.Standard, "monitor,pair"), Assert.Single(backend.Starts));
        Assert.Equal(0, backend.Stops);
        Assert.Empty(backend.Updates);
        Assert.Equal(new[] { (UnifiedPlaybackMode.Cinema, "monitor,pair"),
            (UnifiedPlaybackMode.Standard, "monitor,pair") }, backend.ModeSwitches);
        Assert.True(pair.IsSelected && monitor.IsSelected);
        Assert.Same(pair, Find(vm, "pair"));
        Assert.Same(monitor, Find(vm, "monitor"));
    }

    [Fact]
    public async Task UnpreparedOutputRequiresApplyEvenWhenModeDidNotChange()
    {
        var backend = Backend(Network("a"));
        using var vm = Create(backend);
        Find(vm, "a").IsSelected = true;
        await vm.StartStopAsync();
        backend.RequiresApply = true; backend.Signal();
        Assert.True(vm.HasPendingMode);
        Assert.True(vm.ApplyModeCommand.CanExecute(null));
        Assert.Contains("新输出", vm.PendingModeHint);
        Assert.Contains("重新投放", vm.PendingModeHint);
        Assert.DoesNotContain("声道", vm.PendingModeHint);
        backend.RequiresApply = false; backend.Signal();
        Assert.False(vm.HasPendingMode);
        Assert.False(vm.ApplyModeCommand.CanExecute(null));
        Assert.Single(backend.Starts);
        backend.RequiresApply = true; backend.Signal();
        await vm.ApplyModeAsync();
        Assert.False(vm.HasPendingMode);
        Assert.Equal(2, backend.Starts.Count);
    }

    [Fact]
    public void BusyModeChangeRestoresViewOnceWithoutTwoWayNotificationRecursion()
    {
        var backend = Backend(Network("a"));
        using var vm = Create(backend);
        var notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(vm.Mode)) return;
            notifications++;
            // This is the main window's state-to-selector-to-state feedback path.
            vm.Mode = vm.Mode;
        };
        backend.IsBusy = true;
        vm.Mode = UnifiedPlaybackMode.Cinema;
        Assert.Equal(UnifiedPlaybackMode.Standard, vm.Mode);
        Assert.Equal(1, notifications);
        backend.IsBusy = false;
        vm.Mode = UnifiedPlaybackMode.Cinema;
        Assert.Equal(UnifiedPlaybackMode.Cinema, vm.Mode);
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task SelectedLocalRemainsVisibleWhenLocalListingIsHidden()
    {
        var backend = Backend(Local("local"), Local("second"));
        using var vm = Create(backend);
        vm.ShowLocalOutputs = true;
        Find(vm, "local").IsSelected = true;
        await vm.StartStopAsync();
        vm.ShowLocalOutputs = false;
        Assert.Equal("local", Assert.Single(vm.Groups.Single().Rows).Key);
        Assert.True(backend.IsPlaying);
        Find(vm, "local").IsSelected = false;
        await vm.WaitForIdleAsync();
        Assert.Empty(vm.Groups);
        Assert.False(backend.IsPlaying);
    }

    [Fact]
    public async Task FailedJoinShowsErrorAndDoesNotPretendThatSelectedDeviceIsPlaying()
    {
        var backend = Backend(Network("a"), Network("b"));
        using var vm = Create(backend);
        Find(vm, "a").IsSelected = true;
        await vm.StartStopAsync();
        backend.UpdateFailure = new IOException("b 连接失败");
        Find(vm, "b").IsSelected = true;
        await vm.WaitForIdleAsync();
        Assert.True(vm.HasError);
        Assert.Contains("b 连接失败", vm.Error);
        Assert.True(Find(vm, "b").IsSelected);
        Assert.DoesNotContain("正在播放", Find(vm, "b").StateText);
        Assert.True(vm.IsPlaying);
        Assert.Equal(0, backend.Stops);
    }

    [Fact]
    public async Task RapidVolumeWritesKeepLatestAndDoNotDisableTheSlider()
    {
        var backend = Backend(Network("a"));
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.VolumeBarrier = blocked.Task;
        using var vm = Create(backend);
        var row = Find(vm, "a");
        row.Volume = 30;
        row.Volume = 40;
        row.Volume = 50;
        backend.Signal(); // Discovery while a request is in flight must not reset the slider.
        Assert.Equal(50, row.Volume);
        Assert.True(row.CanAdjust);
        blocked.SetResult();
        await vm.WaitForIdleAsync();
        Assert.Equal(50, row.Volume);
        Assert.Equal(50, backend.Volumes["a"]);
        Assert.Equal(new[] { 30, 50 }, backend.VolumeWrites);
    }

    [Fact]
    public async Task VolumeAndDelayAreIndependentPerDeviceAndClampedAtTransportLimits()
    {
        var backend = Backend(Local("a"), Local("b"));
        using var vm = Create(backend);
        vm.ShowLocalOutputs = true;
        Find(vm, "a").Volume = 101;
        Find(vm, "a").Delay = 9999;
        Find(vm, "b").Volume = 12;
        Find(vm, "b").Delay = 235;
        await vm.WaitForIdleAsync();
        Assert.Equal(100, backend.Volumes["a"]);
        Assert.Equal(2000, backend.Delays["a"]);
        Assert.Equal(12, backend.Volumes["b"]);
        Assert.Equal(235, backend.Delays["b"]);
    }

    [Fact]
    public async Task SavedRuntimeStatusCannotResurrectAPlayingOnlineDevice()
    {
        var backend = Backend(Network("a") with { Playing = true, Status = "正在播放" });
        using (var vm = Create(backend)) Find(vm, "a").IsSelected = true;
        backend.Outputs = [];
        using var restored = Create(backend);
        var row = Find(restored, "a");
        Assert.False(row.IsOnline);
        Assert.True(row.IsSelected);
        Assert.DoesNotContain("正在播放", row.StateText);
        Assert.False(restored.CanStart);
        await restored.WaitForIdleAsync();
    }

    [Fact]
    public void CorruptPreferencesFallBackWithoutStartingPlayback()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "windows-unified-outputs.json"), "invalid");
        var backend = Backend(Network("a"));
        using var vm = Create(backend);
        Assert.False(Find(vm, "a").IsSelected);
        Assert.Equal(UnifiedPlaybackMode.Standard, vm.Mode);
        Assert.Empty(backend.Starts);
    }

    [Fact]
    public void DisposedViewModelIgnoresBackendChangesAndCommands()
    {
        var backend = Backend(Network("a"));
        var vm = Create(backend);
        vm.Dispose();
        backend.Outputs = [Network("b")]; backend.Signal();
        Assert.Equal("a", Assert.Single(vm.Groups.Single().Rows).Key);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.ToggleCommand.CanExecute(null));
    }

    private UnifiedOutputsViewModel Create(FakeBackend backend) => new(backend, directory);
    private static UnifiedOutputRow Find(UnifiedOutputsViewModel vm, string key) => vm.Groups.SelectMany(group => group.Rows).Single(row => row.Key == key);
    private static UnifiedOutputDescriptor Network(string key, bool online = true) => new(key, key, online, false);
    private static UnifiedOutputDescriptor Local(string key) => new(key, key, true, true);
    private static FakeBackend Backend(params UnifiedOutputDescriptor[] outputs) => new() { Outputs = outputs };

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class FakeBackend : IUnifiedOutputBackend
    {
        public event Action? Changed;
        public UnifiedOutputDescriptor[] Outputs { get; set; } = [];
        public bool IsPlaying { get; private set; }
        public bool IsBusy { get; set; }
        public bool RequiresApply { get; set; }
        public bool CanSwitchModeInPlace { get; set; }
        public string Status => "";
        public List<(UnifiedPlaybackMode Mode, string Keys)> Starts { get; } = [];
        public List<(UnifiedPlaybackMode Mode, string Keys)> ModeSwitches { get; } = [];
        public List<string> Updates { get; } = [];
        public int Stops { get; private set; }
        public Exception? UpdateFailure { get; set; }
        public Task? VolumeBarrier { get; set; }
        public Dictionary<string, int> Volumes { get; } = [];
        public Dictionary<string, int> Delays { get; } = [];
        public List<int> VolumeWrites { get; } = [];
        public void Signal() => Changed?.Invoke();
        public IReadOnlyList<UnifiedOutputDescriptor> GetOutputs() => Outputs;
        public Task RefreshAsync() { Signal(); return Task.CompletedTask; }
        public Task StartAsync(IReadOnlyCollection<string> selectedKeys, UnifiedPlaybackMode mode)
        {
            Starts.Add((mode, string.Join(',', selectedKeys.Order())));
            IsPlaying = true; RequiresApply = false; Signal(); return Task.CompletedTask;
        }
        public Task UpdateSelectionAsync(IReadOnlyCollection<string> selectedKeys)
        {
            if (UpdateFailure is not null) throw UpdateFailure;
            Updates.Add(string.Join(',', selectedKeys.Order())); Signal(); return Task.CompletedTask;
        }
        public Task<bool> TrySwitchModeAsync(IReadOnlyCollection<string> selectedKeys, UnifiedPlaybackMode mode)
        {
            ModeSwitches.Add((mode, string.Join(',', selectedKeys.Order())));
            return Task.FromResult(CanSwitchModeInPlace);
        }
        public Task StopAsync() { Stops++; IsPlaying = false; Signal(); return Task.CompletedTask; }
        public int GetVolume(string key) => Volumes.GetValueOrDefault(key, 25);
        public int GetDelay(string key) => Delays.GetValueOrDefault(key, 1000);
        public string GetChannelSummary(string key, UnifiedPlaybackMode mode) => mode == UnifiedPlaybackMode.Cinema ? "影院配置" : "立体声";
        public async Task SetVolumeAsync(string key, int value)
        {
            VolumeWrites.Add(value);
            if (VolumeBarrier is not null) await VolumeBarrier;
            Volumes[key] = value; Signal();
        }
        public Task SetDelayAsync(string key, int milliseconds) { Delays[key] = milliseconds; Signal(); return Task.CompletedTask; }
        public void EditChannels(string key) { RequiresApply = true; Signal(); }
    }
}
