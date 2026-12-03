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
    private const int MaximumOnlineCandidates = 8;
    private readonly Func<ReadOnlyMemory<byte>, QqDecodedLyrics> decode;
    private readonly Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>? exactLookup;
    private readonly Func<string, CancellationToken, Task<QqVerifiedSong>>? resolveReference;
    private readonly Func<QqLyricsTrack, CancellationToken, Task<IReadOnlyList<QqLyricsCandidate>>>? searchCandidates;
    private readonly IQqCurrentSongIdentitySource? identitySource;
    private readonly string appData;
    private readonly Func<DateTimeOffset> now;
    private readonly object indexGate = new();
    private DirectoryIndex? index;

    public QqLyricsResolver(QqExactLyricsSource? exactSource = null,
        Func<ReadOnlyMemory<byte>, QqDecodedLyrics>? decoder = null, string? appDataDirectory = null,
        Func<DateTimeOffset>? utcNow = null, IQqCurrentSongIdentitySource? identitySource = null)
        : this(exactSource is null ? null : new Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>(exactSource.GetLyricsAsync),
            decoder, appDataDirectory, utcNow,
            exactSource is null ? null : exactSource.ResolveReferenceAsync,
            exactSource is null ? null : exactSource.SearchCandidatesAsync, identitySource) { }

    internal QqLyricsResolver(Func<QqLyricsTrack, QqVerifiedSong, CancellationToken, Task<QqLyricsSnapshot>>? exactLookup,
        Func<ReadOnlyMemory<byte>, QqDecodedLyrics>? decoder, string? appDataDirectory,
        Func<DateTimeOffset>? utcNow,
        Func<string, CancellationToken, Task<QqVerifiedSong>>? resolveReference = null,
        Func<QqLyricsTrack, CancellationToken, Task<IReadOnlyList<QqLyricsCandidate>>>? searchCandidates = null,
        IQqCurrentSongIdentitySource? identitySource = null)
    {
        this.exactLookup = exactLookup;
        this.resolveReference = resolveReference;
        this.searchCandidates = searchCandidates;
        this.identitySource = identitySource;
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
        var identityStatus = options.ReadCurrentSongId ? "本机当前歌曲编号尚未取得" : "本机当前歌曲编号读取未开启";
        if (options.ReadCurrentSongId && (!string.IsNullOrWhiteSpace(options.SelectedSongId) || options.ConfirmedSong is not null))
        {
            var preflight = await ReadMappingPreflightAsync(track, cancellationToken).ConfigureAwait(false);
            identityStatus = preflight.Status;
            if (preflight.CurrentTrackMismatch)
                return new(Status: "QQ 当前歌曲已变化，等待系统媒体信息更新", IdentityStatus: identityStatus, RevokeExisting: true);
        }
        if (!string.IsNullOrWhiteSpace(options.SelectedSongId))
        {
            var selected = await ReadSelectedAsync(track, options.SelectedSongId, cancellationToken).ConfigureAwait(false);
            return await SupplementCandidatesAsync(track, options, selected,
                identityStatus + "；" + (selected.HasLyrics ? "已使用用户手动选定的 QQ 歌曲映射" : "未能取得用户手动选定歌曲的歌词"), cancellationToken).ConfigureAwait(false);
        }
        if (!ValidSearchTrack(track)) return new(Status: "等待 QQ 音乐提供有效曲目信息和时长", IdentityStatus: identityStatus);

        QqLyricsSnapshot? exactFailure = null;
        if (options.ConfirmedSong is { } confirmed)
        {
            if (!QqExactLyricsSource.MatchesTrack(track, confirmed))
                return new(Status: "已确认的 QQ 歌曲与当前播放信息不一致", IdentityStatus: identityStatus);
            var exact = await ReadLyricsAsync(track, confirmed, cancellationToken).ConfigureAwait(false);
            if (exact.HasLyrics)
                return await SupplementCandidatesAsync(track, options, exact, identityStatus + "；已使用当前曲目确认的 QQ 歌曲映射", cancellationToken).ConfigureAwait(false);
            exactFailure = exact;
        }
        if (options.ReadCurrentSongId)
        {
            var native = await ReadNativeAsync(track, cancellationToken).ConfigureAwait(false);
            identityStatus = native.Status;
            if (native.CurrentTrackMismatch)
                return new(Status: "QQ 当前歌曲已变化，等待系统媒体信息更新", IdentityStatus: identityStatus, RevokeExisting: true);
            if (native.Snapshot is { } nativeLyrics)
            {
                if (nativeLyrics.HasLyrics)
                    return await SupplementCandidatesAsync(track, options, nativeLyrics, identityStatus, cancellationToken).ConfigureAwait(false);
                exactFailure ??= nativeLyrics;
            }
        }

        var local = ValidTrack(track, options.AllowFuzzyMatch)
            ? await ReadLocalAsync(track, options, cancellationToken).ConfigureAwait(false)
            : new LocalRead(LocalStatus("等待 QQ 音乐提供完整曲目信息和时长"), null);
        if (local.Strict.Snapshot.HasLyrics)
            return await SupplementCandidatesAsync(track, options, local.Strict.Snapshot, identityStatus, cancellationToken).ConfigureAwait(false);

        var search = options.SearchQqOnline
            ? await SearchAsync(track, cancellationToken).ConfigureAwait(false)
            : new CandidateSearch([], "QQ 在线候选搜索未开启");
        QqLyricsSnapshot? automatic = null;
        var strong = search.Candidates.Where(candidate => candidate.StrongMatch).ToArray();
        if (strong.Length == 1)
        {
            var candidate = strong[0];
            automatic = await ReadLyricsAsync(TrackForSong(track, candidate.Song), candidate.Song, cancellationToken).ConfigureAwait(false);
            if (automatic.HasLyrics)
                return Attach(automatic with { Status = $"已按唯一强匹配候选读取 QQ 歌词 · {automatic.LineCount} 行",
                    Source = "QQ 在线候选 · QQ 自家接口", Confidence = "QQ 候选匹配；不是本机当前歌曲编号的证明" }, identityStatus, search);
        }

        var fallback = local.Strict;
        if (options.AllowFuzzyMatch && local.State is { } state)
            fallback = await Task.Run(() => ReadFuzzyCandidates(track, state.Root, state.FuzzyCandidates, state.Loaded, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (fallback.Snapshot.HasLyrics) return Attach(fallback.Snapshot, identityStatus, search);
        // Missing local files do not revoke a same-recording document previously verified by exact ID.
        // A conflicting or unsafe local candidate does, even if the online service is only temporarily down.
        var final = exactFailure is { RetainExistingOnMiss: true } && !fallback.DefiniteRejection ? exactFailure : automatic ?? fallback.Snapshot;
        if (!final.HasLyrics && fallback.DefiniteRejection)
            final = final with { RetainExistingOnMiss = false };
        if (search.Candidates.Count > 0 && automatic is null)
            final = final with { Status = $"找到 {search.Candidates.Count} 个 QQ 候选，请手动选择对应版本" };
        if (!final.HasLyrics && search.Transient && !fallback.DefiniteRejection)
            final = final with { RetainExistingOnMiss = true };
        return Attach(final, identityStatus, search);
    }

    private async Task<QqLyricsSnapshot> ReadSelectedAsync(QqLyricsTrack track, string selectedId, CancellationToken token)
    {
        if (!IsSongKey(selectedId)) return new(Status: "手动选定的 QQ 歌曲编号无效，未发送歌词");
        if (resolveReference is null) return new(Status: "QQ 歌曲信息核验服务暂不可用");
        try
        {
            var song = await BoundedAsync(cancellation => resolveReference(selectedId, cancellation), token).ConfigureAwait(false);
            if (!SongKeyMatches(selectedId, song) || !ValidSong(song))
                return new(Status: "手动选定歌曲的 QQ 编号或曲目信息未通过核验");
            var result = await ReadLyricsAsync(TrackForSong(track, song), song, token).ConfigureAwait(false);
            return result.HasLyrics ? result with { Status = $"已读取手动选定的 QQ 歌词 · {result.LineCount} 行",
                Source = "手动选定 · QQ 自家接口", Confidence = "用户手动选定 QQ 歌曲；允许覆盖当前媒体标签" } : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (SemanticFailure(error))
        { return new(Status: "手动选定的 QQ 歌曲未通过核验，未发送歌词"); }
        catch (Exception error) when (TransientFailure(error))
        { return new(Status: "手动选定的 QQ 歌曲暂时不可读，稍后重试", RetainExistingOnMiss: true); }
    }

    private async Task<NativeLookup> ReadMappingPreflightAsync(QqLyricsTrack track, CancellationToken token)
    {
        if (identitySource is null) return new(null, "当前 QQ 版本未提供可用的只读歌曲编号适配");
        try
        {
            var read = await BoundedAsync(cancellation => identitySource.ReadAsync(track, cancellation), token, 5).ConfigureAwait(false);
            if (read.CurrentTrackMismatch || read.Identity is { } identity && !NativeMatchesTrack(track, identity))
                return new(null, "QQ 本机播放状态与系统媒体曲目信息不一致，等待更新", true);
            // This guard compares the player state to SMTC, never to the user's chosen ID.
            // A correction can intentionally map different API metadata and remains authoritative.
            return new(null, read.Identity is null ? CleanStatus(read.Status) : "QQ 本机播放状态与系统媒体信息一致；保留用户歌曲映射");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new(null, "QQ 本机播放状态预检暂不可用，继续使用用户歌曲映射"); }
    }

    private async Task<NativeLookup> ReadNativeAsync(QqLyricsTrack track, CancellationToken token)
    {
        if (identitySource is null) return new(null, "当前 QQ 版本未提供可用的只读歌曲编号适配");
        try
        {
            var first = await BoundedAsync(cancellation => identitySource.ReadAsync(track, cancellation), token, 5).ConfigureAwait(false);
            if (first.CurrentTrackMismatch) return new(null, CleanStatus(first.Status), true);
            if (first.Identity is not { } identity) return new(null, CleanStatus(first.Status));
            if (!NativeMatchesTrack(track, identity)) return new(null, "QQ 本机播放状态与系统媒体曲目信息不一致，等待更新", true);
            if (resolveReference is null) return new(null, "已读取本机编号，但 QQ 曲目信息核验服务暂不可用");
            var song = await BoundedAsync(cancellation => resolveReference(identity.SongId, cancellation), token).ConfigureAwait(false);
            if (!SongKeyMatches(identity.SongId, song) || !QqExactLyricsSource.MatchesTrack(track, song))
                return new(null, "QQ 本机编号与 QQ 接口返回的完整曲目信息不一致，未采用");
            var second = await BoundedAsync(cancellation => identitySource.ReadAsync(track, cancellation), token, 5).ConfigureAwait(false);
            if (second.CurrentTrackMismatch || !SameNativeIdentity(track, identity, second.Identity))
                return new(null, "QQ 本机歌曲或进程已改变，已丢弃过期编号", true);
            var lyrics = await ReadLyricsAsync(track, song, token).ConfigureAwait(false);
            if (!lyrics.HasLyrics) return new(lyrics, "QQ 本机歌曲编号已核验，歌词暂时未取得");
            // SMTC updates can lag QQ's own state. Recheck after network waits as well as relying
            // on the coordinator generation, so a stale native ID never becomes current proof.
            var final = await BoundedAsync(cancellation => identitySource.ReadAsync(track, cancellation), token, 5).ConfigureAwait(false);
            if (final.CurrentTrackMismatch || !SameNativeIdentity(track, identity, final.Identity))
                return new(null, "QQ 本机歌曲或进程已改变，已丢弃过期歌词", true);
            return new(lyrics with { Status = $"已按 QQ 当前歌曲编号读取歌词 · {lyrics.LineCount} 行",
                Source = "QQ 当前歌曲编号 · QQ 自家接口", Confidence = "本机当前歌曲编号、进程和 QQ 接口完整曲目信息已核验" },
                "已只读核验 QQ 当前歌曲编号和完整曲目信息");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (SemanticFailure(error) || error is UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception)
        { return new(null, "QQ 本机歌曲编号未通过只读核验，已改用其他歌词来源"); }
        catch (Exception error) when (TransientFailure(error))
        { return new(new(Status: "QQ 当前歌曲编号核验暂时不可用，稍后重试", RetainExistingOnMiss: true), "QQ 本机歌曲编号暂时不可用，已改用其他歌词来源"); }
    }

    private async Task<QqLyricsSnapshot> ReadLyricsAsync(QqLyricsTrack track, QqVerifiedSong song, CancellationToken token)
    {
        if (exactLookup is null) return new(Status: "明确歌曲 ID 的读取服务暂不可用");
        try { return await BoundedAsync(cancellation => exactLookup(track, song, cancellation), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (SemanticFailure(error))
        { return new(Status: "QQ 歌词响应未通过曲目或时间轴校验，未发送歌词"); }
        catch (Exception error) when (TransientFailure(error))
        { return new(Status: "QQ 歌曲 ID 获取暂时不可用，稍后重试", RetainExistingOnMiss: true); }
    }

    private async Task<QqLyricsSnapshot> SupplementCandidatesAsync(QqLyricsTrack track, QqLyricsLookupOptions options,
        QqLyricsSnapshot current, string identityStatus, CancellationToken token)
    {
        if (!options.SearchQqOnline || options.CandidateSearchRevision <= 0 || !ValidSearchTrack(track))
            return current with { IdentityStatus = CleanStatus(identityStatus) };
        // Explicit correction searches may enrich any successful source. An error or ambiguous
        // search is supplementary information and cannot revoke that source's lyric body.
        return Attach(current, identityStatus, await SearchAsync(track, token).ConfigureAwait(false));
    }

    private async Task<CandidateSearch> SearchAsync(QqLyricsTrack track, CancellationToken token)
    {
        if (searchCandidates is null) return new([], "QQ 在线候选搜索服务暂不可用");
        try
        {
            var found = await BoundedAsync(cancellation => searchCandidates(track, cancellation), token).ConfigureAwait(false);
            if (found is null || found.Count > MaximumOnlineCandidates)
                return new([], "QQ 在线候选数量或格式未通过校验");
            var safe = found.Where(candidate => candidate is not null && ValidSong(candidate.Song))
                .GroupBy(candidate => candidate.Song.SongId, StringComparer.Ordinal)
                .Select(group =>
                {
                    var preferred = group.OrderByDescending(value => value.Score).ThenBy(value => value.Song.SongMid, StringComparer.Ordinal).First();
                    var unambiguous = group.All(value => value.Song == preferred.Song);
                    return preferred with { Score = Math.Clamp(preferred.Score, 0, 100), MatchSummary = CleanStatus(preferred.MatchSummary),
                        StrongMatch = unambiguous && group.Any(value => value.StrongMatch) && QqSongCandidateMatcher.IsStrongMatch(track, preferred.Song) };
                }).ToArray();
            return new(Array.AsReadOnly(safe), safe.Length == 0 ? "QQ 在线暂未找到可用候选" : $"已找到 {safe.Length} 个 QQ 在线候选，可手动纠正版本");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (SemanticFailure(error))
        { return new([], "QQ 在线候选响应未通过校验"); }
        catch (Exception error) when (TransientFailure(error))
        { return new([], "QQ 在线候选暂时不可用，稍后重试", true); }
    }

    private static QqLyricsSnapshot Attach(QqLyricsSnapshot result, string identityStatus, CandidateSearch search) =>
        result with { Candidates = search.Candidates, IdentityStatus = CleanStatus(identityStatus + "；" + search.Status) };
    private static QqLyricsTrack TrackForSong(QqLyricsTrack original, QqVerifiedSong song) => original with
    { Title = song.Title, Artist = song.Artist, Album = song.Album, DurationSeconds = song.DurationSeconds };
    private static bool IsSongKey(string value) =>
        value.Length is >= 1 and <= 12 && value[0] is >= '1' and <= '9' && value.All(char.IsAsciiDigit) ||
        value.Length == 14 && value.All(char.IsAsciiLetterOrDigit);
    private static bool SongKeyMatches(string key, QqVerifiedSong song) =>
        string.Equals(key, song.SongId, StringComparison.Ordinal) || string.Equals(key, song.SongMid, StringComparison.Ordinal);
    private static bool ValidSong(QqVerifiedSong song) => song is not null &&
        new[] { song.Title, song.Artist, song.Album }.All(value => value is not null && value.Length <= 1024) &&
        QqExactLyricsSource.MatchesTrack(new("QQMusic.exe", song.Title, song.Artist, song.Album, song.DurationSeconds, ""), song);
    private static bool NativeMatchesTrack(QqLyricsTrack track, QqCurrentSongIdentity identity) =>
        identity.ProcessId > 0 && identity.ProcessStartUtcTicks > 0 && IsSongKey(identity.SongId) &&
        Same(track.Title, identity.Title) && SameNativeArtist(track.Artist, identity.Artist) && Same(track.Album, identity.Album) &&
        double.IsFinite(identity.DurationSeconds) && identity.DurationSeconds is >= 0 and <= 86400 &&
        track.DurationSeconds > 0 && (identity.DurationSeconds == 0 || Math.Abs(track.DurationSeconds - identity.DurationSeconds) <= 1.05);
    private static bool SameNativeIdentity(QqLyricsTrack track, QqCurrentSongIdentity expected, QqCurrentSongIdentity? actual) => actual is not null &&
        NativeMatchesTrack(track, actual) &&
        expected.SongId == actual.SongId && expected.ProcessId == actual.ProcessId && expected.ProcessStartUtcTicks == actual.ProcessStartUtcTicks &&
        Same(expected.Title, actual.Title) && SameNativeArtist(expected.Artist, actual.Artist) && Same(expected.Album, actual.Album) &&
        // QQ reports 0 while ended/paused. Unknown-to-known timing alone is not a new identity;
        // any known duration must still match SMTC, and the API independently verifies its duration.
        (expected.DurationSeconds == 0 || actual.DurationSeconds == 0 || Math.Abs(expected.DurationSeconds - actual.DurationSeconds) <= 0.001);
    private static bool SemanticFailure(Exception error) => error is InvalidDataException or FormatException or ArgumentException or OverflowException or RegexMatchTimeoutException;
    private static bool TransientFailure(Exception error) => error is IOException or HttpRequestException or TimeoutException or OperationCanceledException;
    private static string CleanStatus(string value)
    {
        var text = (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        return text.Length > 512 ? text[..512] : text;
    }
    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token, int seconds = 15)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await operation(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("QQ 歌词操作超过有界等待时间。"); }
    }

    private async Task<LocalRead> ReadLocalAsync(QqLyricsTrack track, QqLyricsLookupOptions options, CancellationToken token)
    {
        try
        {
            return await Task.Run(() => ReadStrictLocal(track, options.CacheDirectory, options.AllowFuzzyMatch, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(LocalStatus("QQ 歌词目录暂时不可读，稍后重试", definiteRejection: error is not IOException,
                transient: error is IOException), null);
        }
    }

    private LocalRead ReadStrictLocal(QqLyricsTrack track, string? configuredDirectory, bool allowFuzzy, CancellationToken token)
    {
        var root = FindCacheDirectory(configuredDirectory);
        if (root is null) return new(LocalStatus("未找到 QQ 音乐自己的歌词缓存目录"), null);
        var entries = GetIndex(root, token);
        if (entries is null) return new(LocalStatus("QQ 歌词目录项目过多，已停止自动匹配", definiteRejection: true), null);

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
        return new(strict, allowFuzzy ? new(root, candidates, loaded) : null);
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
    private static bool ValidSearchTrack(QqLyricsTrack track) => !string.IsNullOrWhiteSpace(track.Title) &&
        new[] { track.Title, track.Artist, track.Album }.All(value => value is not null && value.Length <= 1024) &&
        double.IsFinite(track.DurationSeconds) && track.DurationSeconds is >= 0 and <= 86400;
    private static bool MetadataMatches(QqLyricsTrack track, QqDecodedLyrics lyrics) =>
        Same(track.Title, lyrics.Title) && Same(track.Artist, lyrics.Artist) && Same(track.Album, lyrics.Album);
    private static bool Same(string expected, string? value) => !string.IsNullOrWhiteSpace(value) &&
        string.Equals(Normalize(expected), Normalize(value), StringComparison.OrdinalIgnoreCase);
    private static bool SameNativeArtist(string expected, string? value) =>
        !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(value) && string.Equals(
            string.Join('/', Normalize(expected).Split('/').Select(part => part.Trim())),
            string.Join('/', Normalize(value).Split('/').Select(part => part.Trim())), StringComparison.OrdinalIgnoreCase);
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
    private sealed record LocalRead(LocalLookup Strict, LocalReadState? State);
    private sealed record LocalReadState(string Root, IReadOnlyList<LocalCandidate> FuzzyCandidates, Dictionary<string, LoadedCandidate> Loaded);
    private sealed record NativeLookup(QqLyricsSnapshot? Snapshot, string Status, bool CurrentTrackMismatch = false);
    private sealed record CandidateSearch(IReadOnlyList<QqLyricsCandidate> Candidates, string Status, bool Transient = false);
    private sealed record LocalCandidate(string Name, int DurationSeconds, bool IsQrc);
    private sealed record LoadedCandidate(QqDecodedLyrics? Lyrics, bool Transient);
    private sealed record DirectoryIndex(string Root, DateTimeOffset Expires, DateTime LastWriteTimeUtc, string[]? Names);
}
