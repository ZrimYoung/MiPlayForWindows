using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>Reads only QQ's configured lyric directory, with strict matching before an optional metadata-only fallback.</summary>
internal sealed class QqLyricsResolver : IQqLyricsResolver
{
    private const int MaximumDirectoryEntries = 20_000;
    private const int MaximumCandidates = 16;
    private const int MaximumFileBytes = 512 * 1024;
    private readonly Func<ReadOnlyMemory<byte>, QqDecodedLyrics> decode;
    private readonly Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>? exactLookup;
    private readonly string appData;
    private readonly Func<DateTimeOffset> now;
    private readonly object indexGate = new();
    private DirectoryIndex? index;

    public QqLyricsResolver(QqExactLyricsSource? exactSource = null,
        Func<ReadOnlyMemory<byte>, QqDecodedLyrics>? decoder = null, string? appDataDirectory = null,
        Func<DateTimeOffset>? utcNow = null)
        : this(exactSource is null ? null : new Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>(exactSource.GetLyricsAsync), decoder, appDataDirectory, utcNow) { }

    internal QqLyricsResolver(Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>? exactLookup,
        Func<ReadOnlyMemory<byte>, QqDecodedLyrics>? decoder, string? appDataDirectory,
        Func<DateTimeOffset>? utcNow)
    {
        this.exactLookup = exactLookup;
        decode = decoder ?? QqLyricsDecoder.Decode;
        appData = appDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        now = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<QqLyricsSnapshot> ResolveAsync(QqLyricsTrack track, QqLyricsLookupOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Enabled) return new(Status: "QQ 音乐歌词未开启");
        if (!track.IsQq) return new(Status: "当前来源不是 QQ 音乐");
        if (!ValidTrack(track, options.AllowFuzzyMatch)) return new(Status: "等待 QQ 音乐提供完整曲目信息和时长");

        QqLyricsSnapshot? exactFailure = null;
        if (options.ConfirmedSong is { } confirmed)
        {
            if (!QqExactLyricsSource.MatchesTrack(track, confirmed))
                return new(Status: "已确认的 QQ 歌曲与当前播放信息不一致");
            if (exactLookup is not null)
            {
                try
                {
                    var exact = await exactLookup(track, confirmed, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (exact.HasLyrics) return exact;
                    exactFailure = exact;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException or RegexMatchTimeoutException)
                { exactFailure = new(Status: "QQ 歌词响应未通过曲目或时间轴校验，未发送歌词"); }
                catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException or OperationCanceledException)
                {
                    exactFailure = new(Status: "QQ 歌曲 ID 获取暂时不可用，稍后重试", RetainExistingOnMiss: true);
                }
            }
            else exactFailure = new(Status: "明确歌曲 ID 的读取服务暂不可用");
        }
        LocalLookup local;
        try
        {
            local = await Task.Run(() => ReadLocal(track, options.CacheDirectory, options.AllowFuzzyMatch, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            local = LocalStatus("QQ 歌词目录暂时不可读，稍后重试", definiteRejection: error is not IOException,
                transient: error is IOException);
        }
        if (local.Snapshot.HasLyrics) return local.Snapshot;
        // Missing local files do not revoke a same-recording document previously verified by exact ID.
        // A conflicting or unsafe local candidate does, even if the online service is only temporarily down.
        return exactFailure is { RetainExistingOnMiss: true } && !local.DefiniteRejection ? exactFailure : local.Snapshot;
    }

    private LocalLookup ReadLocal(QqLyricsTrack track, string? configuredDirectory, bool allowFuzzy, CancellationToken token)
    {
        var root = FindCacheDirectory(configuredDirectory);
        if (root is null) return LocalStatus("未找到 QQ 音乐自己的歌词缓存目录");
        var entries = GetIndex(root, token);
        if (entries is null) return LocalStatus("QQ 歌词目录项目过多，已停止自动匹配", definiteRejection: true);

        // Match the entire recording, rather than splitting at separators which can occur in an artist or title.
        var prefix = FilenamePart(track.Artist) + " - " + FilenamePart(track.Title) + " - ";
        var album = " - " + FilenamePart(track.Album);
        var candidates = new List<LocalCandidate>();
        var strictCandidates = new List<LocalCandidate>();
        foreach (var name in entries)
        {
            token.ThrowIfCancellationRequested();
            var suffix = name.EndsWith("_qm.qrc", StringComparison.OrdinalIgnoreCase) ? "_qm.qrc" : "_qm.lrc";
            var stem = Normalize(name[..^suffix.Length]);
            if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !stem.EndsWith(album, StringComparison.OrdinalIgnoreCase)) continue;
            var numberLength = stem.Length - prefix.Length - album.Length;
            if (numberLength <= 0 || !int.TryParse(stem.AsSpan(prefix.Length, numberLength), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var seconds) || seconds is < 0 or > 86400) continue;
            var candidate = new LocalCandidate(name, seconds, suffix == "_qm.qrc");
            // Keep each list bounded even if the directory has many recordings. Strict matches still
            // take precedence when unrelated durations would exceed the fuzzy candidate budget.
            if (allowFuzzy && candidates.Count <= MaximumCandidates) candidates.Add(candidate);
            if (track.DurationSeconds > 0 && Math.Abs(seconds - track.DurationSeconds) <= 1.05 && strictCandidates.Count <= MaximumCandidates)
                strictCandidates.Add(candidate);
        }

        // Decode a stable file at most once in this lookup, including a strict-to-fuzzy fallback.
        // This temporary map is never persisted and cannot carry a body across track changes.
        var loaded = new Dictionary<string, LoadedCandidate>(StringComparer.Ordinal);
        var strict = ReadStrictCandidates(track, root, strictCandidates, loaded, token);
        if (strict.Snapshot.HasLyrics || !allowFuzzy) return strict;
        return ReadFuzzyCandidates(track, root, candidates, loaded, token);
    }

    private LocalLookup ReadStrictCandidates(QqLyricsTrack track, string root, IReadOnlyList<LocalCandidate> candidates,
        Dictionary<string, LoadedCandidate> loaded, CancellationToken token)
    {
        if (candidates.Count > MaximumCandidates) return LocalStatus("QQ 歌词候选过多，无法确认当前版本", definiteRejection: true);
        if (candidates.Count == 0) return LocalStatus("尚未找到完整对应当前歌曲的本地歌词，稍后重试");

        QqDecodedLyrics? selected = null;
        var transient = false;
        var rejected = false;
        var decodedCount = 0;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var result = LoadCandidate(root, candidate, loaded, token);
            if (result.Lyrics is not { } lyrics) { transient |= result.Transient; rejected |= !result.Transient; continue; }
            if (!MetadataMatches(track, lyrics) || !ValidTimeline(track, lyrics)) { rejected = true; continue; }
            decodedCount++;
            if (selected is not null && !Equivalent(selected, lyrics))
                return LocalStatus("本地歌词候选内容冲突，未发送歌词", definiteRejection: true);
            if (selected is null || lyrics.WordCount > selected.WordCount) selected = lyrics;
        }

        // An unreadable or rejected alternative is not evidence that all matching candidates agree.
        if (rejected) return LocalStatus("缓存歌词的曲目、版本或时间轴未通过校验，未发送歌词", definiteRejection: true);
        if (transient && candidates.Count > 1)
            return LocalStatus("QQ 歌词多个候选未能完整校验，未发送歌词", definiteRejection: true);
        if (transient) return LocalStatus("QQ 歌词缓存正在更新，稍后重试", transient: true);
        if (selected is null || decodedCount == 0) return LocalStatus("没有可确认的本地歌词");
        return LocalDocument(selected, fuzzy: false);
    }

    private LocalLookup ReadFuzzyCandidates(QqLyricsTrack track, string root, IReadOnlyList<LocalCandidate> candidates,
        Dictionary<string, LoadedCandidate> loaded, CancellationToken token)
    {
        if (candidates.Count > MaximumCandidates) return LocalStatus("QQ 歌词候选过多，无法进行模糊匹配", definiteRejection: true);
        if (candidates.Count == 0) return LocalStatus("尚未找到歌名、歌手和专辑完整一致的本地歌词，稍后重试");
        var transient = false;
        var rejected = false;
        foreach (var candidate in candidates
            .OrderBy(value => track.DurationSeconds > 0 ? Math.Abs(value.DurationSeconds - track.DurationSeconds) : 0)
            .ThenByDescending(value => value.IsQrc)
            .ThenBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(value => value.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var result = LoadCandidate(root, candidate, loaded, token);
            if (result.Lyrics is not { } lyrics) { transient |= result.Transient; rejected |= !result.Transient; continue; }
            // Fuzzy relaxes recording duration and candidate agreement, never the three complete
            // metadata fields, version labels, format limits, or original absolute time bounds.
            if (!MetadataMatches(track, lyrics) || !ValidAbsoluteTimeline(lyrics)) { rejected = true; continue; }
            var document = LocalDocument(lyrics, fuzzy: true);
            if (document.Snapshot.HasLyrics) return document;
            rejected = true;
        }
        if (!rejected && transient && candidates.Count == 1)
            return LocalStatus("QQ 歌词缓存正在更新，稍后重试", transient: true);
        return LocalStatus("QQ 本地歌词未通过完整曲目信息、格式或时间边界校验，未发送歌词", definiteRejection: true);
    }

    private LoadedCandidate LoadCandidate(string root, LocalCandidate candidate,
        Dictionary<string, LoadedCandidate> loaded, CancellationToken token)
    {
        if (loaded.TryGetValue(candidate.Name, out var cached)) return cached;
        LoadedCandidate result;
        try { result = new(decode(ReadStableFile(Path.Combine(root, candidate.Name), token)), false); }
        catch (OperationCanceledException) { throw; }
        catch (InvalidDataException) { result = new(null, false); }
        catch (IOException) { result = new(null, true); }
        catch (Exception error) when (error is FormatException or ArgumentException or OverflowException or RegexMatchTimeoutException or UnauthorizedAccessException)
        { result = new(null, false); }
        loaded.Add(candidate.Name, result);
        return result;
    }

    private static LocalLookup LocalDocument(QqDecodedLyrics selected, bool fuzzy)
    {
        try
        {
            var lrc = selected.ToLrc();
            if (string.IsNullOrWhiteSpace(lrc)) return LocalStatus("QQ 本地歌词没有可发送的时间轴", definiteRejection: true);
            return new(new(lrc, $"已读取 QQ 本地歌词 · {selected.LineCount} 行 · {(fuzzy ? "模糊匹配" : "严格匹配")}（实验）", selected.LineCount, selected.WordCount,
                "QQ 本地缓存", fuzzy ? "模糊匹配：歌名、歌手和专辑一致；未严格确认时长及候选内容，时间轴未拉伸" : "曲目、专辑、时长和内容严格校验"), false);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or FormatException)
        { return LocalStatus("歌词超过投送限制或无法安全转换，未发送歌词", definiteRejection: true); }
    }

    private string? FindCacheDirectory(string? configured)
    {
        string? result;
        if (!string.IsNullOrWhiteSpace(configured)) result = configured.Trim();
        else
        {
            var ini = Path.Combine(appData, "Tencent", "QQMusic", "WebkitCachePath.ini");
            var info = new FileInfo(ini);
            if (!info.Exists || info.Length > 16 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var setting = File.ReadLines(ini).Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("Path=", StringComparison.Ordinal));
            if (setting is null) return null;
            var cache = setting[5..].Trim();
            if (!LocalAbsolutePath(cache)) return null;
            result = Path.Combine(Path.GetDirectoryName(cache) ?? "", "QQMusicLyricNew");
        }
        if (!LocalAbsolutePath(result)) return null;
        result = Path.GetFullPath(result);
        var directory = new DirectoryInfo(result);
        return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0 ? result : null;
    }

    private static bool LocalAbsolutePath(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal)) return false;
        try { return new DriveInfo(Path.GetPathRoot(value)!).DriveType != DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    private string[]? GetIndex(string root, CancellationToken token)
    {
        lock (indexGate)
        {
            if (index is { } cached && string.Equals(root, cached.Root, StringComparison.OrdinalIgnoreCase) && now() < cached.Expires)
                return cached.Names;
            var written = Directory.GetLastWriteTimeUtc(root);
            if (index is { } unchanged && string.Equals(root, unchanged.Root, StringComparison.OrdinalIgnoreCase) &&
                written == unchanged.LastWriteTimeUtc)
            {
                index = unchanged with { Expires = now().AddSeconds(3) };
                return unchanged.Names;
            }
            var names = new List<string>();
            var count = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaximumDirectoryEntries) { index = new(root, now().AddSeconds(3), written, null); return null; }
                var name = Path.GetFileName(entry);
                if (name.EndsWith("_qm.qrc", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_qm.lrc", StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
            index = new(root, now().AddSeconds(3), written, names.ToArray());
            return index.Names;
        }
    }

    private static ReadOnlyMemory<byte> ReadStableFile(string path, CancellationToken token)
    {
        var before = new FileInfo(path);
        if (!before.Exists || before.Length <= 0) throw new IOException("Cache file is being updated.");
        if (before.Length > MaximumFileBytes || (before.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsupported cache file.");
        var length = before.Length;
        var written = before.LastWriteTimeUtc;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var result = new byte[checked((int)length)];
        var offset = 0;
        while (offset < result.Length)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(result, offset, result.Length - offset);
            if (read == 0) throw new IOException("Cache file changed.");
            offset += read;
        }
        var after = new FileInfo(path);
        if (!after.Exists || after.Length != length || after.LastWriteTimeUtc != written || stream.Length != length)
            throw new IOException("Cache file changed.");
        return result;
    }

    private static bool ValidTrack(QqLyricsTrack track, bool allowFuzzy) => new[] { track.Title, track.Artist, track.Album }.All(s =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= 1024) && double.IsFinite(track.DurationSeconds) &&
        track.DurationSeconds is >= 0 and <= 86400 && (track.DurationSeconds > 0 || allowFuzzy);
    private static bool MetadataMatches(QqLyricsTrack track, QqDecodedLyrics lyrics) =>
        Same(track.Title, lyrics.Title) && Same(track.Artist, lyrics.Artist) && Same(track.Album, lyrics.Album);
    private static bool Same(string expected, string? value) => !string.IsNullOrWhiteSpace(value) &&
        string.Equals(Normalize(expected), Normalize(value), StringComparison.OrdinalIgnoreCase);
    private static bool ValidTimeline(QqLyricsTrack track, QqDecodedLyrics lyrics) => ValidAbsoluteTimeline(lyrics) &&
        lyrics.LastTimestampMilliseconds <= track.DurationSeconds * 1000 + 1100;
    private static bool ValidAbsoluteTimeline(QqDecodedLyrics lyrics) => lyrics.LineCount > 0 &&
        lyrics.LastTimestampMilliseconds <= QqLyricsDecoder.MaximumTimestampMilliseconds &&
        lyrics.Lines.All(line => line.StartMilliseconds is >= 0 and <= QqLyricsDecoder.MaximumTimestampMilliseconds);

    private static bool Equivalent(QqDecodedLyrics first, QqDecodedLyrics second)
    {
        if (first.ContentHash == second.ContentHash) return true;
        var firstPrecise = first.WordCount > 0 || first.Lines.Any(line => line.EndMilliseconds.HasValue);
        var secondPrecise = second.WordCount > 0 || second.Lines.Any(line => line.EndMilliseconds.HasValue);
        if (firstPrecise && secondPrecise || first.LineCount != second.LineCount) return false;
        // LRC's centisecond precision may discard up to 9 ms of QRC's original millisecond line start.
        return first.Lines.Zip(second.Lines).All(pair =>
            Math.Abs((long)pair.First.StartMilliseconds - pair.Second.StartMilliseconds) <= 9 &&
            string.Equals(pair.First.Text.Normalize(NormalizationForm.FormC), pair.Second.Text.Normalize(NormalizationForm.FormC), StringComparison.Ordinal));
    }
    private static string FilenamePart(string value) => Normalize(new string(value.Select(character => character < 32 || "<>:\"/\\|?*".Contains(character) ? '_' : character).ToArray()));
    private static string Normalize(string value) => string.Join(" ", value.Normalize(NormalizationForm.FormC).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private static LocalLookup LocalStatus(string status, bool definiteRejection = false, bool transient = false) =>
        new(new(Status: status, RetainExistingOnMiss: transient), definiteRejection);
    private sealed record LocalLookup(QqLyricsSnapshot Snapshot, bool DefiniteRejection);
    private sealed record LocalCandidate(string Name, int DurationSeconds, bool IsQrc);
    private sealed record LoadedCandidate(QqDecodedLyrics? Lyrics, bool Transient);
    private sealed record DirectoryIndex(string Root, DateTimeOffset Expires, DateTime LastWriteTimeUtc, string[]? Names);
}
