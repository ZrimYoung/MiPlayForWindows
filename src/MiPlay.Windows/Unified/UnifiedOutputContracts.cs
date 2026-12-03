namespace MiPlay.Windows.Unified;

public enum UnifiedPlaybackMode { Standard, Cinema }

public sealed record UnifiedOutputDescriptor(string Key, string Name, bool Online, bool Local,
    bool StereoPair = false, string Detail = "", bool Playing = false, string Status = "");

public interface IUnifiedOutputBackend
{
    event Action? Changed;
    bool IsPlaying { get; }
    bool IsBusy { get; }
    bool RequiresApply { get; }
    bool CanSwitchModeInPlace => false;
    string Status { get; }
    IReadOnlyList<UnifiedOutputDescriptor> GetOutputs();
    Task RefreshAsync();
    Task StartAsync(IReadOnlyCollection<string> selectedKeys, UnifiedPlaybackMode mode);
    Task<bool> TrySwitchModeAsync(IReadOnlyCollection<string> selectedKeys, UnifiedPlaybackMode mode) => Task.FromResult(false);
    Task UpdateSelectionAsync(IReadOnlyCollection<string> selectedKeys);
    Task StopAsync();
    int GetVolume(string key);
    int GetDelay(string key);
    string GetChannelSummary(string key, UnifiedPlaybackMode mode);
    Task SetVolumeAsync(string key, int value);
    Task SetDelayAsync(string key, int milliseconds);
    void EditChannels(string key);
}
