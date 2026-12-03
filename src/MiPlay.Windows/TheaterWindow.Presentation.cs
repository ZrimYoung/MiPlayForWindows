using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed partial class TheaterWindow
{
    private readonly TheaterSpeakerLayoutView speakerLayout = new();
    private TheaterCaptureReading? lastReading;
    private long discoveryRevision;
    private long reservationRevision = -1;
    private SpeakerTopology[] knownTopology = [];
    private bool dashboardReady;

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var wide = args.NewSize.Width >= 740;
        Workspace.ColumnSpacing = wide ? 16 : 0;
        LayoutColumn.Width = new GridLength(wide ? Math.Min(380, args.NewSize.Width * .44) : 0);
        Grid.SetColumn(LayoutHost, wide ? 1 : 0);
        Grid.SetRow(OutputPane, wide ? 0 : 1);
    }

    private void OnEndpointChanged(object sender, SelectionChangedEventArgs args)
    {
        lastReading = null;
        if (dashboardReady && ReferenceEquals(sender, Endpoint) && SelectedEndpoint is { } selected) preferredEndpointId = selected.Id;
        UpdateCaptureFormatLabels();
        if (dashboardReady) UpdateLoudnessTrack();
        RefreshRoutingPresentation();
    }

    private void UpdateCaptureFormatLabels()
    {
        var loopback = SelectedEndpoint?.IsLoopback ?? (UnifiedEditorMode && applicationSource is null);
        string[] labels = loopback
            ? ["跟随播放端实际格式", "播放端 5.1 布局（后环绕）", "播放端 5.1 布局（侧环绕）", "播放端 7.1 布局"]
            : ["跟随录音端格式", "独占 5.1（后环绕）", "独占 5.1（侧环绕）", "独占 7.1"];
        for (var index = 0; index < labels.Length && index < CaptureFormat.Items.Count; index++)
            if (CaptureFormat.Items[index] is ComboBoxItem item) item.Content = labels[index];
    }

    private void OnFollowMainSource(object sender, RoutedEventArgs args)
    {
        if (playback is not null || audition is not null || preview is not null) return;
        preferredEndpointId = null;
        Endpoint.SelectedItem = null;
        lastReading = null;
        InputFormat.Text = "等待输入信号";
        ChannelLevels.Text = CaptureDetails.Text = "";
        try { SaveProfile(); UpdateControls(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateInputSummary()
    {
        var sourceName = applicationSource?.DisplayName ?? SelectedEndpoint?.Name ??
            (UnifiedEditorMode ? "跟随主窗口音频输入" : null);
        if (sourceName is null)
        {
            InputSummary.Text = "请选择音源";
            return;
        }

        var observing = preview is not null || (playback is not null && !calibrating && audition is null);
        if (lastReading is { } reading)
        {
            var hasSignal = reading.Peaks.Any(peak => peak > .0001f);
            var status = hasSignal ? "有信号" : "暂无信号";
            InputSummary.Text = $"{sourceName} · {reading.Channels.Count} 声道 · {(observing ? status : $"上次检测{status}")}" +
                (reading.LayoutAssumed ? " · 设备未声明位置，按所选或标准7.1布局解释" : "");
        }
        else
        {
            var format = applicationSource is not null ? " · 应用立体声" : CaptureFormat.SelectedIndex > 0 && CaptureFormat.SelectedItem is ComboBoxItem { Content: string name }
                ? $" · {name}" : "";
            InputSummary.Text = $"{sourceName}{format} · {(observing ? "等待播放器出声" : "待检测")}";
        }
    }

    private void RefreshRoutingPresentation()
    {
        if (!dashboardReady) return;
        UpdateSynchronizationDelays();
        UpdateInputSummary();
        var rows = networkRows.Concat(LocalEnabled.IsOn && localRow is { } local ? [local] : Array.Empty<OutputRow>());
        var assignments = new List<TheaterSpeakerLayoutView.Assignment>();
        var outputs = new List<OutputRow>();
        var available = 0;
        foreach (var row in rows)
        {
            if (row.Choice is not { Key: not null } device) continue;
            outputs.Add(row);
            if (row.CanAudition) available++;
            var left = device.StereoPair ? device.Members.FirstOrDefault(member => !member.Right) : null;
            var right = device.StereoPair ? device.Members.FirstOrDefault(member => member.Right) : null;
            assignments.Add(new(device.Name, row.GetMix(), device.Online, device.StereoPair,
                device.StereoPair ? left?.Online == true : null, device.StereoPair ? right?.Online == true : null,
                left?.Name, right?.Name));
        }
        speakerLayout.SetAssignments(assignments);
        UpdateRoomSummary(assignments, outputs);

        var idle = playback is null && audition is null;
        Start.Content = available == 0 ? "开始投放" : $"投放到 {available} 组音响";
        Start.IsEnabled = idle && HasInput && available > 0;
        Calibration.IsEnabled = true;
        EmptyOutputs.Visibility = networkRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Readiness.Text = !idle || preview is not null ? "" : !HasInput ? "先选择音源" :
            available == 0 ? "请添加可用音响并分配声道" : "";
        Readiness.Visibility = Readiness.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (UnifiedEditorMode) Readiness.Visibility = Visibility.Collapsed;
        UpdateChannelSignals();
        RefreshDraft();
    }

    private void BindCaptureSourceSnapshot(DesktopSnapshot snapshot)
    {
        // The chosen capture already uses this snapshot. Older queued source events
        // must not invalidate the meter generation after the capture starts.
        reservationRevision = Math.Max(reservationRevision, snapshot.Revision);
        applicationSource = snapshot.AudioSource;
    }

    private void OnDiscoveryChanged(object? sender, DesktopSnapshot snapshot)
    {
        // The controller also publishes playback progress. Only rebind the list when a scan changes the topology.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || snapshot.Revision < reservationRevision) return;
            reservationRevision = snapshot.Revision;
            if (applicationSource != snapshot.AudioSource)
            {
                applicationSource = snapshot.AudioSource;
                preview?.Cancel();
                captureGeneration++;
                lastReading = null;
                InputFormat.Text = "等待输入信号";
                ChannelLevels.Text = CaptureDetails.Text = "";
                UpdateControls();
            }
            var ordinary = snapshot.Speakers.Any(s => s.Selected);
            if (reserved != snapshot.TheaterActive || HasOrdinaryCast != ordinary)
            {
                reserved = snapshot.TheaterActive;
                HasOrdinaryCast = ordinary;
                UpdateInputSummary();
                UpdateChannelSignals();
            }
            if (snapshot.Scanning) return;
            if (closing || !dashboardReady || snapshot.Revision <= discoveryRevision || playback is not null || audition is not null) return;
            discoveryRevision = snapshot.Revision;
            var topology = snapshot.Speakers.Select(card => new SpeakerTopology(card.Id, card.Name, card.Online,
                card.GroupId, card.GroupName, card.Channel)).OrderBy(card => card.Id, StringComparer.Ordinal).ToArray();
            if (knownTopology.SequenceEqual(topology))
            {
                UpdateSynchronizationDelays();
                foreach (var row in networkRows) UpdateDashboardTiming(row);
                if (localRow is not null) UpdateDashboardTiming(localRow);
                return;
            }
            knownTopology = topology;
            RefreshNetworkChoices();
            UpdateControls();
        });
    }

    private sealed record SpeakerTopology(string Id, string Name, bool Online, string Group, string GroupName, string Channel);
}
