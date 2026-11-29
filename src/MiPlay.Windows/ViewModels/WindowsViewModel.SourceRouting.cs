using System.Collections.ObjectModel;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows.ViewModels;

public sealed partial class WindowsViewModel
{
    private static readonly AudioSourceItem FollowSystemOutput = new("", "跟随系统默认输出");
    private AudioSourceItem selectedDirectOutputDevice = FollowSystemOutput;
    private AudioSourceItem? savedFixedOutputDevice;
    private IReadOnlyList<AudioSourceItem> availableDirectOutputDevices = [];
    private bool refreshingDirectOutputDevices, updatingDirectOutputChoices, canEditChannelRoutes;

    public ObservableCollection<AudioSourceItem> DirectOutputDevices { get; } = [FollowSystemOutput];
    public ObservableCollection<IndependentChannelRouteItem> IndependentChannelRoutes { get; } = [];
    public bool CanChooseDirectOutput => CanChangeAudioSource && !refreshingDirectOutputDevices;
    public bool CanEditChannelRoutes => canEditChannelRoutes;
    public string DirectOutputHint => savedFixedOutputDevice is null
        ? "系统声音跟随 Windows 默认播放设备。选择单个应用时，直接捕获该应用的声音。"
        : $"系统声音固定采集“{selectedDirectOutputDevice.DisplayName}”；设备断开时会提示，不会自动改用其它输出。单应用音源优先于此设置。";

    public AudioSourceItem SelectedDirectOutputDevice
    {
        get => selectedDirectOutputDevice;
        set
        {
            if (value is null || !CanChooseDirectOutput || updatingDirectOutputChoices ||
                SameEndpoint(value.Id, selectedDirectOutputDevice.Id)) return;
            try { controller.SetFixedOutputDevice(value.Id.Length == 0 ? null : value); }
            catch (Exception exception) { ErrorText = exception.Message; Notify(); }
        }
    }

    public async Task RefreshDirectOutputDevicesAsync()
    {
        if (disposed || refreshingDirectOutputDevices) return;
        refreshingDirectOutputDevices = true;
        Notify(nameof(CanChooseDirectOutput));
        try
        {
            var outputs = await Task.Run(controller.GetDirectOutputDevices);
            if (disposed) return;
            availableDirectOutputDevices = outputs;
            UpdateDirectOutputSelection();
        }
        catch (Exception exception) { if (!disposed) ErrorText = $"无法读取电脑输出设备：{exception.Message}"; }
        finally
        {
            refreshingDirectOutputDevices = false;
            if (!disposed)
            {
                Notify(nameof(CanChooseDirectOutput));
                Notify(nameof(DirectOutputHint));
            }
        }
    }

    // Called at the end of Apply, after the standard source/route state is updated.
    private void ApplySourceRouting(DesktopSnapshot snapshot)
    {
        savedFixedOutputDevice = snapshot.FixedOutputDevice;
        UpdateDirectOutputSelection();
        Notify(nameof(CanChooseDirectOutput));
        Notify(nameof(DirectOutputHint));
        Set(ref canEditChannelRoutes, !snapshot.TheaterActive && snapshot.Speakers.All(s => !s.Selected &&
            s.State is "Idle" or "Error"), nameof(CanEditChannelRoutes));
        var speakers = snapshot.Speakers.Where(s => string.IsNullOrEmpty(s.GroupId)).ToArray();
        var ids = speakers.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var removed in IndependentChannelRoutes.Where(item => !ids.Contains(item.Id)).ToArray())
            IndependentChannelRoutes.Remove(removed);
        foreach (var speaker in speakers)
        {
            var item = IndependentChannelRoutes.FirstOrDefault(row => string.Equals(row.Id, speaker.Id, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new(this, speaker.Id);
                IndependentChannelRoutes.Add(item);
            }
            item.Update(speaker, CanEditChannelRoutes);
        }
    }

    private void UpdateDirectOutputSelection()
    {
        updatingDirectOutputChoices = true;
        try
        {
            var choices = new List<AudioSourceItem> { FollowSystemOutput };
            choices.AddRange(availableDirectOutputDevices);
            if (savedFixedOutputDevice is { } output && !choices.Any(item => SameEndpoint(item.Id, output.Id)))
            {
                var name = DirectOutputDevices.FirstOrDefault(item => SameEndpoint(item.Id, output.Id))?.DisplayName ?? output.DisplayName;
                choices.Add(new(output.Id, name.EndsWith("（未连接）", StringComparison.Ordinal) ? name : $"{name}（未连接）"));
            }

            // Keep the collection and unchanged device objects alive. Clearing the
            // list clears ComboBox.SelectedItem even when our selected value is equal.
            var desired = choices.DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).Select(incoming =>
            {
                var existing = DirectOutputDevices.FirstOrDefault(item => SameEndpoint(item.Id, incoming.Id));
                return existing is not null && existing.DisplayName == incoming.DisplayName &&
                    existing.ProcessId == incoming.ProcessId && existing.ProcessStartedAt == incoming.ProcessStartedAt
                    ? existing : incoming;
            }).ToArray();
            for (var index = 0; index < desired.Length; index++)
            {
                var previousIndex = -1;
                for (var candidate = index; candidate < DirectOutputDevices.Count; candidate++)
                    if (SameEndpoint(DirectOutputDevices[candidate].Id, desired[index].Id))
                    { previousIndex = candidate; break; }
                if (previousIndex < 0) DirectOutputDevices.Insert(index, desired[index]);
                else
                {
                    if (previousIndex != index) DirectOutputDevices.Move(previousIndex, index);
                    if (!ReferenceEquals(DirectOutputDevices[index], desired[index]))
                        DirectOutputDevices[index] = desired[index];
                }
            }
            while (DirectOutputDevices.Count > desired.Length) DirectOutputDevices.RemoveAt(DirectOutputDevices.Count - 1);
            selectedDirectOutputDevice = DirectOutputDevices.First(item => SameEndpoint(item.Id, savedFixedOutputDevice?.Id ?? ""));
            // Renames/reconnections can replace the selected object. Always rebind
            // to the actual list item, while suppressing two-way binding writes.
            Notify(nameof(SelectedDirectOutputDevice));
        }
        finally { updatingDirectOutputChoices = false; }
    }

    internal Task SetIndependentChannelRouteAsync(string id, AudioChannelRoute route) =>
        RunAsync(() => controller.SetChannelRouteAsync(id, route));
}

public sealed class IndependentChannelRouteItem(WindowsViewModel owner, string id) : ObservableModel
{
    private string name = "";
    private int channelRouteIndex;
    private bool canEdit;
    public string Id { get; } = id;
    public string Name => name;
    public bool CanEdit => canEdit;
    public string[] Choices { get; } = ["立体声", "只播放左声道", "只播放右声道"];
    public int ChannelRouteIndex
    {
        get => channelRouteIndex;
        set
        {
            if (!canEdit || value is < 0 or > 2 || channelRouteIndex == value) return;
            _ = owner.SetIndependentChannelRouteAsync(Id, (AudioChannelRoute)value);
        }
    }
    internal void Update(SpeakerCard speaker, bool editable)
    {
        Set(ref name, speaker.Name, nameof(Name));
        Set(ref channelRouteIndex, (int)speaker.ChannelRoute, nameof(ChannelRouteIndex));
        Set(ref canEdit, editable, nameof(CanEdit));
    }
}
