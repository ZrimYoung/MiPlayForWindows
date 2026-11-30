using System.Text.Json;

namespace MiPlay.Windows.Unified;

internal sealed record UnifiedOutputSaved(UnifiedPlaybackMode Mode, bool ShowLocalOutputs,
    string[] SelectedKeys, UnifiedOutputDescriptor[] KnownOutputs);

/// <summary>Saves desired selection and known identities, never playback state or online status.</summary>
internal sealed class UnifiedOutputPreferences(string directory)
{
    private readonly string path = Path.Combine(directory, "windows-unified-outputs.json");
    public UnifiedOutputSaved Load()
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return Empty();
            var saved = JsonSerializer.Deserialize<UnifiedOutputSaved>(File.ReadAllText(path));
            if (saved is null) return Empty();
            var selected = (saved.SelectedKeys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToArray();
            var outputs = (saved.KnownOutputs ?? []).Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Key))
                .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Take(2000).Select(item => item with { Online = false, Detail = "", Playing = false, Status = "" }).ToArray();
            return new(Enum.IsDefined(saved.Mode) ? saved.Mode : UnifiedPlaybackMode.Standard, saved.ShowLocalOutputs, selected, outputs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return Empty(); }
    }
    public string? Save(UnifiedOutputSaved saved)
    {
        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved));
            File.Move(temporary, path, true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "设备选择未能保存，请检查配置目录。";
        }
    }
    private static UnifiedOutputSaved Empty() => new(UnifiedPlaybackMode.Standard, false, [], []);
}
