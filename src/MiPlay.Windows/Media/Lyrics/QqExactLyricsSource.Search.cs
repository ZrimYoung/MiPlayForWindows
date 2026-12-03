using System.Text.Json;

namespace MiPlay.Windows.Media.Lyrics;

internal sealed partial class QqExactLyricsSource
{
    private readonly SemaphoreSlim searchGate = new(1, 1);
    private readonly Dictionary<string, SearchCacheEntry> searchCache = new(StringComparer.Ordinal);
    private const int MaximumSearchCacheEntries = 64;
    private static readonly TimeSpan SearchCacheLifetime = TimeSpan.FromSeconds(30);

    /// <summary>Anonymous QQ search with at most one QQ-owned fallback. Scores never prove the native ID.</summary>
    public async Task<IReadOnlyList<QqLyricsCandidate>> SearchCandidatesAsync(QqLyricsTrack track, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        if (!track.IsQq || !ValidSearchText(track.Title, required: true) || !ValidSearchText(track.Artist, required: true) ||
            !ValidSearchText(track.Album, required: false) || !double.IsFinite(track.DurationSeconds) || track.DurationSeconds is < 0 or > 86400)
            return Array.Empty<QqLyricsCandidate>();
        var query = QqSongCandidateMatcher.NormalizeText(track.Title) + " " + QqSongCandidateMatcher.NormalizeText(track.Artist);
        if (query.Length > 256 || System.Text.Encoding.UTF8.GetByteCount(query) > 1024) return Array.Empty<QqLyricsCandidate>();
        var key = track.Fingerprint;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        var entered = false;
        var cachedFailure = false;
        try
        {
            await searchGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            entered = true;
            var now = utcNow();
            foreach (var expired in searchCache.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) searchCache.Remove(expired);
            if (searchCache.TryGetValue(key, out var cached))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (cached.Failure is { } failure) { cachedFailure = true; throw RecreateSearchFailure(failure); }
                return cached.Candidates!;
            }
            // QQ's public search chunk supplies these same fields to SearchCgiService.
            // No login state, remote URLs or third-party lyric service is accepted here.
            using var response = await RequestAsync("music.search.SearchCgiService", "DoSearchForQQMusicDesktop", new
            {
                search_type = 0, query, page_num = 1, num_per_page = 20,
                remoteplace = "txt.yqq.center"
            }, timeout.Token).ConfigureAwait(false);
            var data = Data(response);
            if (!data.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object ||
                !body.TryGetProperty("song", out var songs) || songs.ValueKind != JsonValueKind.Object ||
                !songs.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("QQ 未返回可核对的歌曲候选。");
            var parsed = new List<QqVerifiedSong>();
            if (list.GetArrayLength() == 0)
            {
                // The current desktop endpoint can anonymously return a successful empty
                // table even for a known recording. One fixed QQ-owned legacy search is the
                // only fallback, under this same total deadline and response bound.
                using var legacy = await ReadLegacySearchAsync(query, timeout.Token).ConfigureAwait(false);
                foreach (var value in LegacySearchList(legacy).EnumerateArray().Take(40))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (ReadLegacySearchSong(value) is { } song) parsed.Add(song);
                }
            }
            else
            {
                foreach (var value in list.EnumerateArray().Take(40))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (ReadSearchSong(value) is { } song) parsed.Add(song);
                }
            }
            // Conflicting records for either identifier cannot become an automatic strong match.
            var valid = parsed.GroupBy(song => song.SongId, StringComparer.Ordinal)
                .Where(group => group.Distinct().Count() == 1).Select(group => group.First()).ToArray();
            var conflictingMids = valid.GroupBy(song => song.SongMid, StringComparer.Ordinal)
                .Where(group => group.Select(song => song.SongId).Distinct(StringComparer.Ordinal).Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var result = Array.AsReadOnly(valid.Where(song => !conflictingMids.Contains(song.SongMid))
                .Select(song => QqSongCandidateMatcher.Evaluate(track, song)).OrderByDescending(candidate => candidate.StrongMatch)
                .ThenByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Song.SongId, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.Song.SongMid, StringComparer.Ordinal).Take(8).ToArray());
            timeout.Token.ThrowIfCancellationRequested();
            StoreSearchCache(key, new(utcNow().Add(SearchCacheLifetime), result, null));
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (entered) StoreSearchCache(key, new(utcNow().Add(SearchCacheLifetime), null, SearchFailure.Timeout));
            throw new TimeoutException("QQ 歌曲候选查询超时，请稍后重试。");
        }
        catch (HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entered && !cachedFailure) StoreSearchCache(key, new(utcNow().Add(SearchCacheLifetime), null, SearchFailure.Http));
            throw;
        }
        catch (InvalidDataException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entered && !cachedFailure) StoreSearchCache(key, new(utcNow().Add(SearchCacheLifetime), null, SearchFailure.InvalidData));
            throw;
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entered && !cachedFailure) StoreSearchCache(key, new(utcNow().Add(SearchCacheLifetime), null, SearchFailure.Http));
            throw;
        }
        finally { if (entered) searchGate.Release(); }
    }

    private void StoreSearchCache(string key, SearchCacheEntry value)
    {
        if (!searchCache.ContainsKey(key) && searchCache.Count >= MaximumSearchCacheEntries)
        {
            var oldest = searchCache.OrderBy(pair => pair.Value.Expires).ThenBy(pair => pair.Key, StringComparer.Ordinal).First().Key;
            searchCache.Remove(oldest);
        }
        searchCache[key] = value;
    }

    private static QqVerifiedSong? ReadSearchSong(JsonElement track) => ReadSearchSongCore(track, legacy: false);
    private static QqVerifiedSong? ReadLegacySearchSong(JsonElement track) => ReadSearchSongCore(track, legacy: true);
    private static QqVerifiedSong? ReadSearchSongCore(JsonElement track, bool legacy)
    {
        if (track.ValueKind != JsonValueKind.Object) return null;
        var id = ReadSongId(track, legacy ? "songid" : "id");
        var mid = ReadString(track, legacy ? "songmid" : "mid");
        var title = legacy ? ReadString(track, "songname") : FirstText(track, "title", "name");
        if (!legacy)
        {
            var name = ReadString(track, "name");
            var subtitle = ReadString(track, "subtitle");
            if (!ValidSearchText(name, false) || !ValidSearchText(subtitle, false)) return null;
            // Search can expose an edition label separately from its display title.
            // Preserve differing name/subtitle text, rather than silently promoting the
            // unqualified base title to a strong match for a Live/Remix/etc. recording.
            if (!string.IsNullOrWhiteSpace(name) && !SameText(title, name, required: true)) title += " (" + name + ")";
            if (!string.IsNullOrWhiteSpace(subtitle) && !SameText(title, subtitle, required: true) &&
                !title.EndsWith("(" + subtitle + ")", StringComparison.OrdinalIgnoreCase) &&
                !title.EndsWith("（" + subtitle + "）", StringComparison.OrdinalIgnoreCase) &&
                !title.EndsWith(" - " + subtitle, StringComparison.OrdinalIgnoreCase)) title += " (" + subtitle + ")";
        }
        var album = legacy ? ReadString(track, "albumname") : track.TryGetProperty("album", out var albumData) && albumData.ValueKind == JsonValueKind.Object ? FirstText(albumData, "title", "name") : "";
        if (id is null || !Mid.IsMatch(mid) || !ValidSearchText(title, true) || !ValidSearchText(album, false) ||
            !track.TryGetProperty("singer", out var singerData) || singerData.ValueKind != JsonValueKind.Array || singerData.GetArrayLength() is < 1 or > 16) return null;
        var artists = singerData.EnumerateArray().Select(singer => ReadString(singer, "name")).ToArray();
        if (artists.Any(artist => !ValidSearchText(artist, true))) return null;
        var artistText = string.Join(" / ", artists);
        if (!ValidSearchText(artistText, true)) return null;
        var duration = 0d;
        if (track.TryGetProperty("interval", out var interval) && interval.ValueKind != JsonValueKind.Null &&
            (interval.ValueKind != JsonValueKind.Number || !interval.TryGetDouble(out duration) || !double.IsFinite(duration) || duration is < 0 or > 86400)) return null;
        return new(id, mid, title, artistText, album, duration);
    }

    private async Task<JsonDocument> ReadLegacySearchAsync(string query, CancellationToken token)
    {
        var uri = new Uri("https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&w=" + Uri.EscapeDataString(query) +
            "&p=1&n=20&ct=24&qqmusic_ver=1298&remoteplace=txt.yqq.song&t=0&aggr=1&cr=1&catZhida=1&lossless=0&flag_qc=0");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = new("https://y.qq.com/");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36 MiPlay-QQ-Lyrics/1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).WaitAsync(token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("QQ 歌曲候选服务暂不可用。", null, response.StatusCode);
        var bytes = await ReadBoundedAsync(response.Content, token).ConfigureAwait(false);
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { throw new InvalidDataException("QQ 返回了无法识别的歌曲候选。"); }
        try { _ = LegacySearchList(document); return document; }
        catch { document.Dispose(); throw; }
    }

    private static JsonElement LegacySearchList(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsZero(root, "code") ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object ||
            !song.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("QQ 未返回可核对的歌曲候选。");
        return list;
    }

    private static bool ValidSearchText(string value, bool required)
    {
        if (value.Length > 1024 || value.Any(char.IsControl) || required && string.IsNullOrWhiteSpace(value)) return false;
        try { _ = value.Normalize(System.Text.NormalizationForm.FormC); return true; }
        catch (ArgumentException) { return false; }
    }
    private static Exception RecreateSearchFailure(SearchFailure failure) => failure switch
    {
        SearchFailure.Timeout => new TimeoutException("QQ 歌曲候选查询超时，请稍后重试。"),
        SearchFailure.InvalidData => new InvalidDataException("QQ 歌曲候选响应暂不可用。"),
        _ => new HttpRequestException("QQ 歌曲候选服务暂不可用。")
    };
    private sealed record SearchCacheEntry(DateTimeOffset Expires, IReadOnlyList<QqLyricsCandidate>? Candidates, SearchFailure? Failure);
    private enum SearchFailure { Http, Timeout, InvalidData }
}
