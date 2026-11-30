using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiPlay.Core.Audio;

namespace MiPlay.Windows.Audio;

/// <summary>Stores only hashed recording identities, preferences and scalar measurements; never audio.</summary>
internal sealed class TrackLoudnessStore(string directory)
{
    private readonly string path = Path.Combine(directory, "track-loudness.json");
    internal string Status { get; private set; } = "";

    internal TrackLoudnessState? Load()
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) return null;
            return JsonSerializer.Deserialize<TrackLoudnessState>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Status = "响度记录未能读取，本次使用默认设置。"; return null; }
    }

    internal async Task<bool> SaveAsync(TrackLoudnessState state)
    {
        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state)).ConfigureAwait(false);
            File.Move(temporary, path, true);
            Status = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Status = "响度记录未能保存，请检查配置目录。"; return false; }
    }
}

internal static class TrackLoudnessBinding
{
    internal static TrackLoudnessTrack? Create(string source, string title, string artist, string album,
        double duration, double position, bool playing, string captureContext)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(title) ||
            !double.IsFinite(duration) || !double.IsFinite(position)) return null;
        // Artwork changes and playback-control tokens do not create a new recording.
        var identity = JsonSerializer.Serialize(new[] { source, title, artist, album,
            Math.Round(duration, 1).ToString("F1", CultureInfo.InvariantCulture), captureContext });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new(hash, title, Math.Max(0, position), Math.Max(0, duration), playing);
    }
}
