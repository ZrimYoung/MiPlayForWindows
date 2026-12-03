using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>
/// Fetches explicitly identified QQ recordings and bounded same-source search candidates.
/// No account access, cookies or player control; QQ does not promise this web interface.
/// </summary>
internal sealed partial class QqExactLyricsSource : IDisposable
{
    private const int MaximumResponseBytes = 1024 * 1024;
    private const int MaximumLyricBytes = 64 * 1024;
    private const int MaximumRedirects = 4;
    private static readonly Uri ApiUri = new("https://u.y.qq.com/cgi-bin/musicu.fcg");
    private static readonly Regex NumericId = new(@"\A[1-9][0-9]{0,11}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Mid = new(@"\A[A-Za-z0-9]{14}\z", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly HttpClient client;
    private readonly TimeSpan deadline;
    private readonly Func<DateTimeOffset> utcNow;

    public QqExactLyricsSource(HttpMessageHandler? handler = null, TimeSpan? deadline = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        if (handler is HttpClientHandler http)
        {
            http.AllowAutoRedirect = false;
            http.UseCookies = false;
            http.Credentials = null;
            http.UseDefaultCredentials = false;
        }
        else if (handler is SocketsHttpHandler sockets)
        {
            sockets.AllowAutoRedirect = false;
            sockets.UseCookies = false;
            sockets.Credentials = null;
            sockets.DefaultProxyCredentials = null;
        }
        client = new(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, Credentials = null,
            DefaultProxyCredentials = null, PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None, ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        this.deadline = deadline is { } requested && requested > TimeSpan.Zero && requested <= TimeSpan.FromSeconds(30)
            ? requested : TimeSpan.FromSeconds(15);
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<QqVerifiedSong> ResolveReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        reference = reference.Trim();
        if (reference.Length is 0 or > 2048) throw new ArgumentException("请输入 QQ 歌曲 ID 或歌曲分享链接。", nameof(reference));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        try
        {
            var key = TryKey(reference);
            if (key is null)
            {
                if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri) || !IsAllowedShareUri(uri))
                    throw new ArgumentException("仅支持 QQ 音乐 HTTPS 歌曲分享链接或明确的歌曲 ID。", nameof(reference));
                key = await ResolveShareAsync(uri, timeout.Token).ConfigureAwait(false);
            }
            var song = await ReadSongAsync(key, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return song;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("QQ 歌曲关联查询超时，请稍后重试。"); }
    }

    public async Task<QqLyricsSnapshot> GetLyricsAsync(QqLyricsTrack track, QqVerifiedSong song,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MatchesTrack(track, song)) return new(Status: "关联的 QQ 歌曲与当前播放不一致");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        try
        {
            using var response = await RequestAsync("music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo", new
            {
                songID = long.Parse(song.SongId, CultureInfo.InvariantCulture), songMID = song.SongMid,
                crypt = 0, qrc = 0, trans = 0, roma = 0
            }, timeout.Token).ConfigureAwait(false);
            var data = Data(response);
            if (ReadSongId(data, "songID") != song.SongId || !IsZero(data, "crypt"))
                throw new InvalidDataException("QQ 歌词响应未能确认相同的歌曲 ID。");
            var text = ReadString(data, "lyric");
            if (string.IsNullOrWhiteSpace(text)) return new(Status: "这首 QQ 歌曲暂未提供可同步歌词");
            if (text.Length > MaximumLyricBytes) throw new InvalidDataException("QQ 歌词超过读取大小限制。");
            if (!Regex.IsMatch(text, @"\[[0-9]{1,3}:[0-9]{2}(?:[.:][0-9]{1,3})?\]", RegexOptions.CultureInvariant))
            {
                try
                {
                    var bytes = Convert.FromBase64String(text);
                    if (bytes.Length > MaximumLyricBytes) throw new InvalidDataException("QQ 歌词超过读取大小限制。");
                    text = StrictUtf8.GetString(bytes);
                }
                catch (Exception error) when (error is FormatException or DecoderFallbackException)
                { throw new InvalidDataException("QQ 返回了无法识别的歌词格式。"); }
            }
            if (Encoding.UTF8.GetByteCount(text) > MaximumLyricBytes)
                throw new InvalidDataException("QQ 歌词超过读取大小限制。");
            var decoded = QqLyricsDecoder.Parse(text);
            if (decoded.LineCount == 0) return new(Status: "这首 QQ 歌曲暂未提供可同步歌词");
            if (decoded.LastTimestampMilliseconds > (song.DurationSeconds + 15) * 1000)
                throw new InvalidDataException("QQ 歌词时间轴与已关联歌曲时长不符。");
            var lrc = decoded.ToLrc();
            timeout.Token.ThrowIfCancellationRequested();
            return new(lrc, $"已按 QQ 歌曲 ID 读取歌词 · {decoded.LineCount} 行", decoded.LineCount,
                decoded.WordCount, "QQ 自家接口", "已确认歌曲 ID");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("QQ 歌词查询超时，请稍后重试。"); }
        catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException or DecoderFallbackException)
        {
            // A corrupt or differently identified response is not a temporary read failure:
            // the coordinator must withdraw it rather than preserve old lyrics as a retry.
            return new(Status: "QQ 歌词响应未通过曲目或时间轴校验，未发送歌词");
        }
    }

    public static bool MatchesTrack(QqLyricsTrack track, QqVerifiedSong song) => track.IsQq &&
        NumericId.IsMatch(song.SongId ?? "") && Mid.IsMatch(song.SongMid ?? "") &&
        SameText(track.Title, song.Title, required: true) && SameArtist(track.Artist, song.Artist) &&
        SameText(track.Album, song.Album) && double.IsFinite(track.DurationSeconds) &&
        double.IsFinite(song.DurationSeconds) && track.DurationSeconds is > 0 and <= 86400 &&
        song.DurationSeconds is > 0 and <= 86400 && Math.Abs(track.DurationSeconds - song.DurationSeconds) <= 1.05;

    public static bool IsAllowedShareUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= 2048 &&
        (uri.IdnHost.Equals("c6.y.qq.com", StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.Equals("y.qq.com", StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.Equals("i.y.qq.com", StringComparison.OrdinalIgnoreCase));

    private async Task<SongKey> ResolveShareAsync(Uri uri, CancellationToken token)
    {
        for (var redirects = 0; redirects <= MaximumRedirects; redirects++)
        {
            if (!IsAllowedShareUri(uri)) throw new InvalidDataException("QQ 分享链接跳转到了不支持的地址。");
            if (KeyFromUri(uri) is { } found) return found;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 MiPlay-QQ-Lyrics/1");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .WaitAsync(token).ConfigureAwait(false);
            Uri? next = null;
            if (IsRedirect(response.StatusCode))
            {
                if (response.Headers.Location is { } location) next = location.IsAbsoluteUri ? location : new(uri, location);
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                var page = Encoding.UTF8.GetString(await ReadBoundedAsync(response.Content, token).ConfigureAwait(false));
                next = StaticRedirect(uri, page);
            }
            if (next is null || redirects == MaximumRedirects)
                throw new InvalidDataException("无法从分享链接确认唯一的 QQ 歌曲 ID。");
            uri = next;
        }
        throw new InvalidDataException("QQ 分享链接跳转次数过多。");
    }

    private async Task<QqVerifiedSong> ReadSongAsync(SongKey key, CancellationToken token)
    {
        object parameter = key.Numeric
            ? new { song_id = long.Parse(key.Value, CultureInfo.InvariantCulture) }
            : new { song_mid = key.Value };
        using var response = await RequestAsync("music.pf_song_detail_svr", "get_song_detail_yqq", parameter, token)
            .ConfigureAwait(false);
        var data = Data(response);
        if (!data.TryGetProperty("track_info", out var track) || track.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QQ 未返回可核对的歌曲信息。");
        var id = ReadSongId(track, "id");
        var mid = ReadString(track, "mid");
        if (id is null || !Mid.IsMatch(mid) || (key.Numeric ? id != key.Value : mid != key.Value))
            throw new InvalidDataException("QQ 返回的歌曲 ID 与分享链接不一致。");
        var title = FirstText(track, "title", "name");
        string album = "";
        if (track.TryGetProperty("album", out var albumData) && albumData.ValueKind == JsonValueKind.Object)
            album = FirstText(albumData, "title", "name");
        var singers = new List<string>();
        if (track.TryGetProperty("singer", out var singerData) && singerData.ValueKind == JsonValueKind.Array)
            foreach (var singer in singerData.EnumerateArray().Take(16))
            {
                var name = ReadString(singer, "name");
                if (!string.IsNullOrWhiteSpace(name)) singers.Add(name);
            }
        var artist = string.Join(" / ", singers);
        var duration = track.TryGetProperty("interval", out var interval) && interval.ValueKind == JsonValueKind.Number && interval.TryGetDouble(out var seconds)
            ? seconds : 0;
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) ||
            !double.IsFinite(duration) || duration is <= 0 or > 86400 || new[] { title, artist, album }.Any(s => s.Length > 1024 || s.Contains('\0')))
            throw new InvalidDataException("QQ 歌曲信息不完整，无法安全关联当前播放。");
        return new(id, mid, title, artist, album, duration);
    }

    private async Task<JsonDocument> RequestAsync(string module, string method, object parameter, CancellationToken token)
    {
        var payload = new { comm = new { ct = 24, cv = 0, format = "json" }, req = new { module, method, param = parameter } };
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUri)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload))
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Referrer = new("https://y.qq.com/");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 MiPlay-QQ-Lyrics/1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .WaitAsync(token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("QQ 歌曲服务暂时不可用。", null, response.StatusCode);
        var bytes = await ReadBoundedAsync(response.Content, token).ConfigureAwait(false);
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { throw new InvalidDataException("QQ 返回了无法识别的歌曲数据。"); }
        try { _ = Data(document); return document; }
        catch { document.Dispose(); throw; }
    }

    private static JsonElement Data(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsZero(root, "code") ||
            !root.TryGetProperty("req", out var request) || request.ValueKind != JsonValueKind.Object ||
            !IsZero(request, "code") || !request.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QQ 未接受这次指定歌曲查询。");
        return data;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("QQ 响应超过读取大小限制。");
        await using var input = await content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > MaximumResponseBytes)
                throw new InvalidDataException("QQ 响应超过读取大小限制。");
            output.Write(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        return output.ToArray();
    }

    private sealed record SongKey(string Value, bool Numeric);
    private static SongKey? TryKey(string text) => NumericId.IsMatch(text) ? new(text, true) : Mid.IsMatch(text) ? new(text, false) : null;

    private static SongKey? KeyFromUri(Uri uri)
    {
        var keys = new List<SongKey>();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && segments[^2].Equals("songDetail", StringComparison.OrdinalIgnoreCase))
        {
            if (TryKey(Uri.UnescapeDataString(segments[^1])) is { } key) keys.Add(key);
            else throw new InvalidDataException("QQ 歌曲链接包含无效的歌曲 ID。");
        }
        else if (segments.Length >= 2 && segments[^2] == "song" && segments[^1].EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            if (TryKey(segments[^1][..^5]) is { } key) keys.Add(key);
        }
        foreach (var field in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = field.Split('=', 2);
            var name = Uri.UnescapeDataString(parts[0]);
            if (!name.Equals("songid", StringComparison.OrdinalIgnoreCase) && !name.Equals("songmid", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("song_id", StringComparison.OrdinalIgnoreCase) && !name.Equals("song_mid", StringComparison.OrdinalIgnoreCase)) continue;
            if (parts.Length != 2 || TryKey(Uri.UnescapeDataString(parts[1])) is not { } key)
                throw new InvalidDataException("QQ 歌曲链接包含无效的歌曲 ID。");
            keys.Add(key);
        }
        // Distinct ID and MID cannot be cross-checked until metadata returns. Reject ambiguous
        // references instead of silently choosing one when a link names multiple recordings.
        var distinct = keys.Distinct().ToArray();
        if (distinct.Length > 1) throw new InvalidDataException("分享链接包含多个歌曲标识，请使用单首歌曲链接。");
        return distinct.SingleOrDefault();
    }

    private static Uri? StaticRedirect(Uri origin, string page)
    {
        var values = new List<string>();
        foreach (Match match in Regex.Matches(page, "(?:window\\.)?location\\.(?:replace|assign)\\(\\s*[\"'](?<url>[^\"'\\r\\n]+)[\"']\\s*\\)|(?:window\\.)?location(?:\\.href)?\\s*=\\s*[\"'](?<url>[^\"'\\r\\n]+)[\"']",
                     RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) values.Add(match.Groups["url"].Value);
        foreach (Match match in Regex.Matches(page, "<meta\\b[^>]*http-equiv\\s*=\\s*[\"']refresh[\"'][^>]*content\\s*=\\s*[\"'][^\"']*?url=(?<url>[^\"']+)[\"']",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) values.Add(match.Groups["url"].Value.Trim());
        var urls = values.Select(value => WebUtility.HtmlDecode(value).Replace("\\/", "/", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length != 1 || !Uri.TryCreate(origin, urls[0], out var next) || !IsAllowedShareUri(next)) return null;
        return next;
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
        HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
    private static string ReadString(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    private static string FirstText(JsonElement value, string first, string second) => ReadString(value, first) is { Length: > 0 } text ? text : ReadString(value, second);
    private static string? ReadSongId(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var field)) return null;
        var id = field.ValueKind == JsonValueKind.String ? field.GetString() :
            field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) ? number.ToString(CultureInfo.InvariantCulture) : null;
        return id is not null && NumericId.IsMatch(id) ? id : null;
    }
    private static bool IsZero(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        ((field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number) && number == 0) ||
         (field.ValueKind == JsonValueKind.String && field.GetString() == "0"));
    private static string Normalize(string? value) => Regex.Replace((value ?? "").Normalize(NormalizationForm.FormC).Trim(), @"\s+", " ");
    private static bool SameText(string left, string right, bool required = false) =>
        (!required || !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)) &&
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    private static bool SameArtist(string left, string right) => SameText(
        Regex.Replace(Normalize(left), @"\s*/\s*", "/"), Regex.Replace(Normalize(right), @"\s*/\s*", "/"), required: true);
    public void Dispose() => client.Dispose();
}
