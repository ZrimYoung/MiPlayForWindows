namespace MiPlay.Desktop;

/// <summary>Shared output timing, independent of capture source and theater routing.</summary>
public sealed record OutputSynchronization(int BufferMilliseconds = 1000,
    Dictionary<string, int>? Corrections = null)
{
    public static string SpeakerKey(string id) => "speaker:" + id;
    public static string LocalKey(string id) => "local:" + id;

    public int Resolve(string key, int fallback)
        => Corrections is not null && Corrections.TryGetValue(key, out var correction)
            ? checked(BufferMilliseconds + correction) : fallback;

    public OutputSynchronization Copy() => new(BufferMilliseconds,
        new Dictionary<string, int>(Corrections ?? [], StringComparer.OrdinalIgnoreCase));

    public void Validate()
    {
        if (BufferMilliseconds is < 0 or > 2000 || Corrections?.Any(pair =>
            string.IsNullOrWhiteSpace(pair.Key) ||
            !(pair.Key.StartsWith("speaker:", StringComparison.OrdinalIgnoreCase) || pair.Key.StartsWith("local:", StringComparison.OrdinalIgnoreCase)) ||
            (long)BufferMilliseconds + pair.Value is < 0 or > 2000) == true)
            throw new ArgumentException("同步后的播放延迟必须在 0–2000 毫秒内。提前已到下限时，请增加整组缓冲再调整。");
    }

    public OutputSynchronization Adjust(IEnumerable<string> keys, int delta)
    {
        var next = Copy();
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
            next.Corrections![key] = checked(next.Corrections.GetValueOrDefault(key) + delta);
        next.Validate();
        return next;
    }
}
