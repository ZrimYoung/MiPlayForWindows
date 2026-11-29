using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace MiPlay.Windows.Appearance;

public sealed class AppearancePreferences : INotifyPropertyChanged
{
    private readonly string path;
    private string theme = "System", background = "Mica";
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Theme { get => theme; set => Set(ref theme, value is "Light" or "Dark" ? value : "System"); }
    public string Background { get => background; set => Set(ref background, value == "Album" ? "Album" : "Mica"); }

    public AppearancePreferences(string directory)
    {
        path = Path.Combine(directory, "appearance.json");
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            theme = values?.GetValueOrDefault("Theme") is "Light" or "Dark" ? values["Theme"] : "System";
            background = values?.GetValueOrDefault("Background") == "Album" ? "Album" : "Mica";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void Set(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var next = new Dictionary<string, string> { ["Theme"] = name == nameof(Theme) ? value : theme,
            ["Background"] = name == nameof(Background) ? value : background };
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next));
        File.Move(temporary, path, true);
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
}
