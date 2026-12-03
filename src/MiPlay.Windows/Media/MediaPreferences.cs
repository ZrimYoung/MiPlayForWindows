using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace MiPlay.Windows.Media;

/// <summary>Only preferences are persisted here; media content never reaches this file.</summary>
public sealed class MediaPreferences : INotifyPropertyChanged
{
    private readonly string path;
    private readonly Func<bool> webpAvailable;
    private bool enabled = true, preserveOriginal = true, appleMusicHighResolution;
    private bool qqLyricsEnabled, qqAllowFuzzyLyrics, qqReadCurrentSongId, qqOnlineLyricsSearch = true;
    private string artworkFormat = "JPEG";
    private int maxDimension = 1024, maxBytes = 256 * 1024, quality = 90;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? Changed;

    public MediaPreferences(string profileDirectory) : this(profileDirectory, () => NativeWebP.IsAvailable) { }
    internal MediaPreferences(string profileDirectory, Func<bool> webpAvailable)
    {
        this.webpAvailable = webpAvailable;
        path = Path.Combine(profileDirectory, "windows-media-preferences.json");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024) return;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path));
            if (saved is null) return;
            enabled = saved.Enabled;
            artworkFormat = saved.ArtworkFormat is "JPEG" or "PNG" or "WebP" ? saved.ArtworkFormat : "JPEG";
            maxDimension = ClampDimension(saved.MaxDimension);
            maxBytes = Math.Clamp(saved.MaxBytes, 48 * 1024, 1024 * 1024);
            quality = Math.Clamp(saved.Quality, 1, 100);
            preserveOriginal = saved.PreserveOriginal;
            appleMusicHighResolution = saved.AppleMusicHighResolution;
            qqLyricsEnabled = saved.QqLyricsEnabled;
            qqAllowFuzzyLyrics = saved.QqAllowFuzzyLyrics;
            qqReadCurrentSongId = saved.QqReadCurrentSongId;
            qqOnlineLyricsSearch = saved.QqOnlineLyricsSearch;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public string[] AvailableFormats => webpAvailable() ? ["JPEG", "PNG", "WebP"] : ["JPEG", "PNG"];
    public bool Enabled { get => enabled; set => Set(ref enabled, value); }
    public string ArtworkFormat { get => artworkFormat; set => Set(ref artworkFormat, value is "PNG" or "WebP" ? value : "JPEG"); }
    public int MaxDimension { get => maxDimension; set => Set(ref maxDimension, ClampDimension(value)); }
    public int MaxBytes { get => maxBytes; set => Set(ref maxBytes, Math.Clamp(value, 48 * 1024, 1024 * 1024)); }
    public int Quality { get => quality; set => Set(ref quality, Math.Clamp(value, 1, 100)); }
    public bool PreserveOriginal { get => preserveOriginal; set => Set(ref preserveOriginal, value); }
    public bool AppleMusicHighResolution { get => appleMusicHighResolution; set => Set(ref appleMusicHighResolution, value); }
    public bool QqLyricsEnabled { get => qqLyricsEnabled; set => Set(ref qqLyricsEnabled, value); }
    public bool QqAllowFuzzyLyrics { get => qqAllowFuzzyLyrics; set => Set(ref qqAllowFuzzyLyrics, value); }
    public bool QqReadCurrentSongId { get => qqReadCurrentSongId; set => Set(ref qqReadCurrentSongId, value); }
    public bool QqOnlineLyricsSearch { get => qqOnlineLyricsSearch; set => Set(ref qqOnlineLyricsSearch, value); }
    public string SaveStatus { get; private set; } = "";
    internal ArtworkOptions Artwork => new(artworkFormat, maxDimension, maxBytes, quality, preserveOriginal);

    public void ResetArtwork()
    {
        artworkFormat = "JPEG"; maxDimension = 1024; maxBytes = 256 * 1024; quality = 90; preserveOriginal = true; appleMusicHighResolution = false;
        Save();
        foreach (var property in new[] { nameof(ArtworkFormat), nameof(MaxDimension), nameof(MaxBytes), nameof(Quality), nameof(PreserveOriginal), nameof(AppleMusicHighResolution) })
            PropertyChanged?.Invoke(this, new(property));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static int ClampDimension(int value) => Math.Clamp(value, 256, 2048);
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; Save(); PropertyChanged?.Invoke(this, new(name)); Changed?.Invoke(this, EventArgs.Empty);
    }
    private void Save()
    {
        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Saved(enabled, artworkFormat, maxDimension, maxBytes, quality, preserveOriginal, appleMusicHighResolution, qqLyricsEnabled, qqAllowFuzzyLyrics, qqReadCurrentSongId, qqOnlineLyricsSearch)));
            File.Move(temporary, path, true); SaveStatus = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SaveStatus = "媒体设置未能保存，请检查配置目录。"; }
        PropertyChanged?.Invoke(this, new(nameof(SaveStatus)));
    }
    private sealed record Saved(bool Enabled = true, string ArtworkFormat = "JPEG", int MaxDimension = 1024,
        int MaxBytes = 256 * 1024, int Quality = 90, bool PreserveOriginal = true, bool AppleMusicHighResolution = false,
        bool QqLyricsEnabled = false, bool QqAllowFuzzyLyrics = false,
        bool QqReadCurrentSongId = false, bool QqOnlineLyricsSearch = true);
}

internal sealed record ArtworkOptions(string Format, int MaxDimension, int MaxBytes, int Quality, bool PreserveOriginal);
