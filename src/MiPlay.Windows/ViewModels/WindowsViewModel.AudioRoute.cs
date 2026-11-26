using System.Windows.Input;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows.ViewModels;

public sealed partial class WindowsViewModel
{
    private static readonly AudioSourceItem FollowPreviousOutput = new("", "跟随投放前的输出设备");
    private readonly RelayCommand saveAudioRouteCommand;
    private DesktopAudioRouteSettings savedAudioRoute = new(), audioRouteDraft = new();
    private IReadOnlyList<AudioSourceItem> availableRouteEndpoints = [];
    private IReadOnlyList<AudioSourceItem> virtualRouteEndpoints = [];
    private IReadOnlyList<AudioSourceItem> monitorRouteEndpoints = [FollowPreviousOutput];
    private bool supportsVirtualAudioRoute, canChangeAudioRoute, refreshingRouteEndpoints, routeEndpointsLoaded;
    private bool savingAudioRoute, updatingRouteChoices;

    public bool SupportsVirtualAudioRoute => supportsVirtualAudioRoute;
    public bool CanEditAudioRoute => !disposed && supportsVirtualAudioRoute && canChangeAudioRoute && !savingAudioRoute;
    public bool CanRefreshAudioRoute => CanEditAudioRoute && !refreshingRouteEndpoints;
    public bool ShowVirtualRouteOptions => audioRouteDraft.Mode == DesktopAudioRouteMode.Virtual;
    public IReadOnlyList<string> AudioRouteModes { get; } = ["直接采集（默认）", "虚拟音频设备"];
    public ICommand SaveAudioRouteCommand => saveAudioRouteCommand;
    public IReadOnlyList<AudioSourceItem> VirtualRouteEndpoints => virtualRouteEndpoints;
    public IReadOnlyList<AudioSourceItem> MonitorRouteEndpoints => monitorRouteEndpoints;

    public int AudioRouteModeIndex
    {
        get => ShowVirtualRouteOptions ? 1 : 0;
        set
        {
            if (!CanEditAudioRoute || value is < 0 or > 1 || value == AudioRouteModeIndex) return;
            SetAudioRouteDraft(audioRouteDraft with { Mode = value == 0 ? DesktopAudioRouteMode.Direct : DesktopAudioRouteMode.Virtual });
            if (ShowVirtualRouteOptions) _ = RefreshAudioRouteEndpointsAsync();
        }
    }

    public AudioSourceItem? SelectedVirtualRouteEndpoint
    {
        get => virtualRouteEndpoints.FirstOrDefault(endpoint => SameEndpoint(endpoint.Id, audioRouteDraft.VirtualEndpointId));
        set
        {
            if (!CanEditAudioRoute || updatingRouteChoices || value is null) return;
            SetAudioRouteDraft(audioRouteDraft with
            {
                VirtualEndpointId = value.Id,
                MonitorEndpointId = SameEndpoint(value.Id, audioRouteDraft.MonitorEndpointId) ? null : audioRouteDraft.MonitorEndpointId
            });
        }
    }

    public AudioSourceItem? SelectedMonitorRouteEndpoint
    {
        get => monitorRouteEndpoints.FirstOrDefault(endpoint => SameEndpoint(endpoint.Id, audioRouteDraft.MonitorEndpointId ?? ""));
        set
        {
            if (!CanEditAudioRoute || updatingRouteChoices || value is null) return;
            SetAudioRouteDraft(audioRouteDraft with { MonitorEndpointId = value.Id.Length == 0 ? null : value.Id });
        }
    }

    public string AudioRouteHint
    {
        get
        {
            if (savingAudioRoute) return "正在保存采集方式…";
            if (!canChangeAudioRoute) return "停止全部投放后可更改采集方式。";
            if (!ShowVirtualRouteOptions) return "从 Windows 当前的输出设备采集。";
            if (refreshingRouteEndpoints) return "正在读取 Windows 输出设备…";
            if (!routeEndpointsLoaded) return "刷新设备列表后选择已安装的虚拟音频设备。";
            if (availableRouteEndpoints.Count == 0) return "未找到输出设备。连接设备后刷新列表。";
            if (!HasAvailableRouteEndpoint(audioRouteDraft.VirtualEndpointId)) return "请选择列表中已连接的虚拟音频设备。";
            if (audioRouteDraft.MonitorEndpointId is { } monitor && !HasAvailableRouteEndpoint(monitor))
                return "请选择已连接的本地播放设备。";
            return "开始投放时临时切换 Windows 默认输出，停止后恢复。";
        }
    }

    private bool CanSaveAudioRoute => CanEditAudioRoute && audioRouteDraft != savedAudioRoute &&
        (!ShowVirtualRouteOptions || (!refreshingRouteEndpoints && HasAvailableRouteEndpoint(audioRouteDraft.VirtualEndpointId) &&
            (audioRouteDraft.MonitorEndpointId is null ||
                (HasAvailableRouteEndpoint(audioRouteDraft.MonitorEndpointId) &&
                    !SameEndpoint(audioRouteDraft.VirtualEndpointId, audioRouteDraft.MonitorEndpointId)))));

    public async Task RefreshAudioRouteEndpointsAsync()
    {
        if (!CanRefreshAudioRoute || !ShowVirtualRouteOptions) return;
        refreshingRouteEndpoints = true;
        NotifyAudioRouteState();
        try
        {
            var endpoints = await Task.Run(controller.GetAudioRouteEndpoints);
            if (disposed) return;
            availableRouteEndpoints = endpoints;
            routeEndpointsLoaded = true;
            RebuildAudioRouteChoices();
        }
        catch (Exception ex) { if (!disposed) ErrorText = $"无法读取 Windows 输出设备：{ex.Message}"; }
        finally
        {
            refreshingRouteEndpoints = false;
            if (!disposed) NotifyAudioRouteState();
        }
    }

    private async Task SaveAudioRouteAsync()
    {
        if (!CanSaveAudioRoute) return;
        var requested = audioRouteDraft;
        var saved = false;
        savingAudioRoute = true;
        ErrorText = "";
        NotifyAudioRouteState();
        try
        {
            await RunAsync(async () =>
            {
                await controller.SetAudioRouteAsync(requested).ConfigureAwait(false);
                saved = true;
            });
            if (saved && !disposed)
            {
                RefreshSnapshot();
                SetAudioRouteDraft(savedAudioRoute);
            }
        }
        finally
        {
            savingAudioRoute = false;
            if (!disposed) NotifyAudioRouteState();
        }
    }

    private void ApplyAudioRoute(DesktopSnapshot snapshot)
    {
        var supportChanged = Set(ref supportsVirtualAudioRoute, snapshot.SupportsVirtualAudioRoute, nameof(SupportsVirtualAudioRoute));
        var gateChanged = canChangeAudioRoute != snapshot.CanChangeAudioRoute;
        canChangeAudioRoute = snapshot.CanChangeAudioRoute;
        var settingsChanged = savedAudioRoute != snapshot.AudioRoute;
        if (settingsChanged)
        {
            var followedSaved = audioRouteDraft == savedAudioRoute;
            savedAudioRoute = snapshot.AudioRoute;
            if (followedSaved) SetAudioRouteDraft(savedAudioRoute);
        }
        if (settingsChanged || gateChanged)
        {
            Notify(nameof(CanMuteLocalOutput));
            Notify(nameof(LocalOutputHint));
            Notify(nameof(AudioSourceHint));
        }
        if (supportChanged || settingsChanged || gateChanged) NotifyAudioRouteState();
    }

    private void SetAudioRouteDraft(DesktopAudioRouteSettings draft)
    {
        if (audioRouteDraft == draft) return;
        var previous = audioRouteDraft;
        audioRouteDraft = draft;
        if (previous.Mode != draft.Mode)
        {
            Notify(nameof(AudioRouteModeIndex));
            Notify(nameof(ShowVirtualRouteOptions));
        }
        if (previous.VirtualEndpointId != draft.VirtualEndpointId || previous.MonitorEndpointId != draft.MonitorEndpointId)
            RebuildAudioRouteChoices();
        NotifyAudioRouteState();
    }

    private void RebuildAudioRouteChoices()
    {
        updatingRouteChoices = true;
        try
        {
            virtualRouteEndpoints = IncludeDisconnected(availableRouteEndpoints, audioRouteDraft.VirtualEndpointId);
            var monitors = availableRouteEndpoints.Where(endpoint => !SameEndpoint(endpoint.Id, audioRouteDraft.VirtualEndpointId));
            monitorRouteEndpoints = [FollowPreviousOutput, ..IncludeDisconnected(monitors, audioRouteDraft.MonitorEndpointId)];
            Notify(nameof(VirtualRouteEndpoints));
            Notify(nameof(MonitorRouteEndpoints));
            Notify(nameof(SelectedVirtualRouteEndpoint));
            Notify(nameof(SelectedMonitorRouteEndpoint));
        }
        finally { updatingRouteChoices = false; }
    }

    private void NotifyAudioRouteState()
    {
        Notify(nameof(CanEditAudioRoute));
        Notify(nameof(CanRefreshAudioRoute));
        Notify(nameof(AudioRouteHint));
        saveAudioRouteCommand.Refresh();
    }

    private static IReadOnlyList<AudioSourceItem> IncludeDisconnected(IEnumerable<AudioSourceItem> endpoints, string? selected)
    {
        var items = endpoints.ToList();
        if (selected is not null && !items.Any(endpoint => SameEndpoint(endpoint.Id, selected)))
            items.Add(new(selected, "已保存的设备（未连接）"));
        return items;
    }

    private bool HasAvailableRouteEndpoint(string? id) => availableRouteEndpoints.Any(endpoint => SameEndpoint(endpoint.Id, id));

    private static bool SameEndpoint(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
