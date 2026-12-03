using System.Text.Json;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>Explicitly confirmed QQ IDs, keyed by a hash. No titles or lyric bodies are persisted.</summary>
internal sealed class QqLyricsBindingsStore(string directory)
{
    private readonly string path = Path.Combine(directory, "windows-qq-lyrics-bindings.json");
    private readonly Dictionary<string, Binding> bindings = Load(Path.Combine(directory, "windows-qq-lyrics-bindings.json"));
    private readonly object gate = new();

    public QqVerifiedSong? Find(QqLyricsTrack track)
    {
        lock (gate)
            return bindings.TryGetValue(track.Fingerprint, out var binding)
                ? new(binding.SongId, binding.SongMid, track.Title, track.Artist, track.Album, track.DurationSeconds) : null;
    }

    public void Confirm(QqLyricsTrack track, QqVerifiedSong song)
    {
        if (!QqExactLyricsSource.MatchesTrack(track, song))
            throw new ArgumentException("QQ 歌曲关联无效。");
        lock (gate)
        {
            var next = new Dictionary<string, Binding>(bindings) { [track.Fingerprint] = new(song.SongId, song.SongMid) };
            while (next.Count > 256) next.Remove(next.Keys.First());
            Save(next);
            bindings.Clear();
            foreach (var pair in next) bindings.Add(pair.Key, pair.Value);
        }
    }

    public void Remove(QqLyricsTrack track)
    {
        lock (gate)
        {
            if (!bindings.ContainsKey(track.Fingerprint)) return;
            var next = new Dictionary<string, Binding>(bindings);
            next.Remove(track.Fingerprint);
            Save(next);
            bindings.Remove(track.Fingerprint);
        }
    }

    private void Save(Dictionary<string, Binding> value)
    {
        Directory.CreateDirectory(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, true);
    }

    private static Dictionary<string, Binding> Load(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return [];
            var saved = JsonSerializer.Deserialize<Dictionary<string, Binding>>(File.ReadAllText(path));
            return (saved ?? []).Where(pair => pair.Key.Length == 64 && pair.Key.All(Uri.IsHexDigit) && pair.Value is not null &&
                ValidId(pair.Value.SongId) && ValidMid(pair.Value.SongMid)).Take(256).ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static bool ValidId(string? value) => value is { Length: >= 1 and <= 12 } && value[0] != '0' && value.All(char.IsAsciiDigit);
    private static bool ValidMid(string? value) => value is { Length: 14 } && value.All(char.IsAsciiLetterOrDigit);
    private sealed record Binding(string SongId, string SongMid);
}
