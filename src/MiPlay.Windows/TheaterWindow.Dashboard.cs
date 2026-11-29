using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed record CinemaOutputRow(string Name, string Roles);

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

    private void UpdateRoomSummary(List<TheaterSpeakerLayoutView.Assignment> assignments)
    {
        room = assignments.ToArray();
        var rows = room.Select(output =>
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
            return new CinemaOutputRow(output.Name, string.Join("、", roles) + state);
        }).ToArray();
        if (!RoomOutputs.SequenceEqual(rows)) RoomOutputs = rows;
    }

    private void UpdateChannelSignals()
    {
        var observing = preview is not null || Casting;
        var peaks = observing ? lastReading?.BusPeaks : null;
        speakerLayout.SetSignals(peaks, audition is null && !OtherSession);
        IReadOnlyList<TheaterChannel>? layout = (TheaterCaptureMode)CaptureFormat.SelectedIndex switch
        {
            TheaterCaptureMode.Exclusive71 => TheaterAudioBlock.Surround71Layout,
            TheaterCaptureMode.Exclusive51 => [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
                TheaterChannel.LowFrequency, TheaterChannel.BackLeft, TheaterChannel.BackRight],
            TheaterCaptureMode.Exclusive51Side => [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter,
                TheaterChannel.LowFrequency, TheaterChannel.SideLeft, TheaterChannel.SideRight],
            _ => lastReading?.Channels
        };
        var applies = SurroundMode != TheaterSurroundMode.Original &&
            (layout is null || TheaterSurroundProcessor.ShouldAddAmbience(layout, SurroundMode));
        Strength.Visibility = applies ? Visibility.Visible : Visibility.Collapsed;
        Strength.IsEnabled = playback is null && audition is null && applies;
        if (lastReading is not null && observing)
            InputSummary.Text += applies ? " · 环境环绕" : " · 原声道播放";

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
        DashboardChanged?.Invoke();
    }
}
