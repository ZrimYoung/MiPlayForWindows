using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed class CinemaOutputRow : ViewModels.ObservableModel
{
    private string name = "", roles = "", pairTiming = "";
    private int delay;
    private bool canAdjust;
    internal Action<int>? AdjustDelay { get; set; }
    public string Name => name;
    public string Roles => roles;
    public string PairTiming => pairTiming;
    public Visibility PairTimingVisibility => pairTiming.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string DelayName => $"{Name} 播放延迟，毫秒";
    public bool CanAdjust => canAdjust;
    public double Delay
    {
        get => delay;
        set
        {
            if (canAdjust && double.IsFinite(value) && value != delay)
                AdjustDelay?.Invoke((int)Math.Clamp(Math.Round(value), 0, 2000));
        }
    }
    internal void UpdateLabels(string label, string role)
    {
        if (Set(ref name, label, nameof(Name))) Notify(nameof(DelayName));
        Set(ref roles, role, nameof(Roles));
    }
    internal void UpdateTiming(int value, string pair, bool enabled)
    {
        Set(ref delay, value, nameof(Delay));
        if (Set(ref pairTiming, pair, nameof(PairTiming))) Notify(nameof(PairTimingVisibility));
        Set(ref canAdjust, enabled, nameof(CanAdjust));
    }
    internal void RestoreDisplayedDelay() => Notify(nameof(Delay));
}

public sealed partial class TheaterWindow
{
    private TheaterProfile? appliedProfile;
    private string appliedJson = "";
    private string? preferredEndpointId;
    private TheaterSpeakerLayoutView.Assignment[] room = [];
    internal event Action? DashboardChanged;
    internal IReadOnlyList<CinemaOutputRow> RoomOutputs { get; private set; } = [];
    internal bool HasDraft { get; private set; }
    internal bool Casting => playback is not null && audition is null && !calibrating;
    private bool reserved;
    internal bool OtherSession => audition is not null || (!Casting && reserved);
    internal bool HasOrdinaryCast { get; private set; }
    internal bool CanStart => Start.IsEnabled;
    internal bool HasOutputs => room.Length > 0;
    internal string SourceSummary => InputSummary.Text;
    internal string DashboardNotice => Error.IsOpen ? Error.Message :
        string.Join(" · ", new[] { Casting ? Status.Text : "", Coverage.Text }.Where(t => t.Length > 0));
    internal IEnumerable<string> PlayingDevices => Casting
        ? activeRoutes.Keys.Select(r => r.SavedDeviceKey!).Where(k => k is not null) : [];

    private void RememberApplied(TheaterProfile profile)
    {
        appliedProfile = profile;
        appliedJson = JsonSerializer.Serialize(profile);
    }

    private void RefreshDraft()
    {
        if (!dashboardReady || appliedProfile is null) return;
        HasDraft = appliedJson != JsonSerializer.Serialize(CurrentProfile());
        var editable = playback is null && audition is null;
        Save.Visibility = Revert.Visibility = HasDraft && editable ? Visibility.Visible : Visibility.Collapsed;
        if (HasDraft && Start.IsEnabled) Start.Content = "应用并投放";
        DashboardChanged?.Invoke();
    }

    private async void OnRevert(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (appliedProfile is null || playback is not null || audition is not null) return;
        await StopInputDetectionAsync();
        dashboardReady = false;
        try { RestoreProfile(appliedProfile); }
        finally { dashboardReady = true; UpdateControls(); }
    });

    private void UpdateRoomSummary(List<TheaterSpeakerLayoutView.Assignment> assignments, List<OutputRow> outputs)
    {
        room = assignments.ToArray();
        var rows = room.Select((output, index) =>
        {
            var channels = output.Mix.Left.Concat(output.Mix.Right).ToHashSet();
            var roles = new List<string>();
            if (channels.Overlaps([TheaterChannel.FrontLeft, TheaterChannel.FrontRight])) roles.Add("前方");
            if (channels.Overlaps([TheaterChannel.SideLeft, TheaterChannel.SideRight, TheaterChannel.BackLeft, TheaterChannel.BackRight])) roles.Add("环绕");
            if (channels.Contains(TheaterChannel.FrontCenter)) roles.Add("中置");
            if (channels.Contains(TheaterChannel.LowFrequency)) roles.Add("低频");
            if (roles.Count == 0) roles.Add("未分配声道");
            var state = !output.IsOnline ? " · 离线" : output.LeftOnline == false ? " · 左侧离线" :
                output.RightOnline == false ? " · 右侧离线" : "";
            var row = outputs[index];
            row.Dashboard.UpdateLabels(output.Name, string.Join("、", roles) + state);
            UpdateDashboardTiming(row);
            return row.Dashboard;
        }).ToArray();
        if (!RoomOutputs.SequenceEqual(rows)) RoomOutputs = rows;
    }

    private int[] BaseDelays(OutputRow row)
    {
        if (row.Choice is not { Key: { } key } choice) return [row.DelayMilliseconds];
        var profile = controller.Synchronization;
        if (row.Local) return [profile.Resolve(MiPlay.Desktop.OutputSynchronization.LocalKey(key), row.DelayMilliseconds)];
        return choice.Members.Select(m => profile.Resolve(MiPlay.Desktop.OutputSynchronization.SpeakerKey(m.Id), row.DelayMilliseconds))
            .DefaultIfEmpty(row.DelayMilliseconds).ToArray();
    }

    private void UpdateDashboardTiming(OutputRow row)
    {
        var times = BaseDelays(row).Select(delay => Math.Clamp(delay + row.DelayTrim, 0, 2000)).ToArray();
        var pair = times.Length == 2 && times[0] != times[1] ? $"左 {times[0]} ms · 右 {times[1]} ms" : "";
        var editable = playback is null && audition is null || activeRoutes.ContainsKey(row) ||
            row.Local && playback is not null && LocalEnabled.IsOn;
        row.Dashboard.UpdateTiming(times[0], pair, editable && (!reserved || playback is not null));
    }

    private void SetDashboardDelay(OutputRow row, int requested)
    {
        var bases = BaseDelays(row);
        // Shift a stereo pair together, retaining any previously calibrated difference.
        var trim = Math.Clamp(requested - bases[0], -bases.Min(), 2000 - bases.Max());
        try
        {
            if (appliedProfile is { } profile && row.SavedDeviceKey is { } key)
            {
                OutputSettings Update(OutputSettings saved) => saved with { DelayTrim = trim };
                if (row.Local && profile.Local is { } local && local.DeviceKey == key)
                    WriteProfile(profile with { Local = Update(local) });
                else if (!row.Local && profile.Outputs?.Any(s => s.DeviceKey == key) == true)
                    WriteProfile(profile with { Outputs = profile.Outputs.Select(s => s.DeviceKey == key ? Update(s) : s).ToArray() });
            }
            row.DelayTrim = trim;
            ApplyDelay(row);
            RefreshRoutingPresentation();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        if (row.Dashboard.Delay != requested) row.Dashboard.RestoreDisplayedDelay();
    }

    private void UpdateChannelSignals()
    {
        var observing = preview is not null || Casting;
        var peaks = observing ? lastReading?.BusPeaks : null;
        speakerLayout.SetSignals(peaks, audition is null && !OtherSession);
        IReadOnlyList<TheaterChannel>? layout = applicationSource is not null ? [TheaterChannel.FrontLeft, TheaterChannel.FrontRight] : (TheaterCaptureMode)CaptureFormat.SelectedIndex switch
        {
            TheaterCaptureMode.Exclusive71 => TheaterAudioBlock.Surround71Layout,
            TheaterCaptureMode.Exclusive51 => [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
                TheaterChannel.LowFrequency, TheaterChannel.BackLeft, TheaterChannel.BackRight],
            TheaterCaptureMode.Exclusive51Side => [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
                TheaterChannel.LowFrequency, TheaterChannel.SideLeft, TheaterChannel.SideRight],
            _ => lastReading?.Channels
        };
        // A 7.1 endpoint can carry stereo packed into the front pair. Keep the control
        // available while Auto is monitoring, including when the native surrounds return.
        var applies = SurroundMode switch
        {
            TheaterSurroundMode.Original => false,
            TheaterSurroundMode.Automatic => true,
            _ => layout is null || TheaterSurroundProcessor.ShouldAddAmbience(layout, SurroundMode)
        };
        Strength.Visibility = applies ? Visibility.Visible : Visibility.Collapsed;
        Strength.IsEnabled = CanAdjustSurround && applies;
        UpdateSurroundHint();
        if (observing && lastReading is { } reading)
        {
            InputSummary.Text += reading.AmbienceTarget switch
            {
                TheaterAmbienceTarget.Rear => " · 正在补后环绕",
                TheaterAmbienceTarget.Side => " · 正在补侧环绕",
                _ => " · 未补环绕"
            };
        }

        ChannelMeters.Visibility = lastReading is null ? Visibility.Collapsed : Visibility.Visible;
        var bus = lastReading?.BusPeaks;
        var hasBusLevels = bus is { Count: >= 8 };
        ProcessedLevelsLabel.Visibility = ProcessedLevels.Visibility = hasBusLevels ? Visibility.Visible : Visibility.Collapsed;
        ProcessedLevels.Text = hasBusLevels
            ? $"后左 {Level(TheaterChannel.BackLeft)}    后右 {Level(TheaterChannel.BackRight)}    " +
              $"侧左 {Level(TheaterChannel.SideLeft)}    侧右 {Level(TheaterChannel.SideRight)}"
            : "";

        string Level(TheaterChannel channel)
        {
            var peak = bus![(int)channel];
            return peak > .0001f ? $"{20 * Math.Log10(peak):F0} dBFS" : "—";
        }

        bool Assigned(TheaterChannel ch) => room.Any(o => o.Mix.Left.Contains(ch) || o.Mix.Right.Contains(ch));
        bool Available(TheaterChannel ch) => room.Any(o =>
            (o.Mix.Left.Contains(ch) && (o.LeftOnline ?? o.IsOnline)) ||
            (o.Mix.Right.Contains(ch) && (o.RightOnline ?? o.IsOnline)));
        var unmapped = new List<string>();
        var offline = new List<string>();
        foreach (var ch in TheaterAudioBlock.Surround71Layout)
        {
            if (peaks is null || (int)ch >= peaks.Count || peaks[(int)ch] <= .0001f || Available(ch)) continue;
            (Assigned(ch) ? offline : unmapped).Add(ChannelName(ch));
        }
        var warnings = new List<string>();
        if (unmapped.Count > 0) warnings.Add("有信号但未分配：" + string.Join("、", unmapped));
        if (offline.Count > 0) warnings.Add("有信号但音响离线：" + string.Join("、", offline));
        if (warnings.Count == 0 && room.Length > 0)
        {
            var missing = new[] { TheaterChannel.FrontLeft, TheaterChannel.FrontRight }.Where(ch => !Assigned(ch)).ToArray();
            if (missing.Length > 0) warnings.Add(string.Join("、", missing.Select(ChannelName)) + "尚未分配");
        }
        Coverage.Text = string.Join(" · ", warnings);
        Coverage.Visibility = warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (UnifiedEditorMode) Coverage.Visibility = Visibility.Collapsed;
        DashboardChanged?.Invoke();
    }
}
