using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MiPlay.Windows.Media;

/// <summary>
/// Uses only the observed AMPLibraryAgent artwork database/images. A strict match
/// to the player's current picture is required; remote_id is never a catalogue identity.
/// </summary>
internal sealed class AppleMusicCachedArtworkResolver : IAppleMusicArtworkResolver
{
    internal const int MaximumCandidates = 128;
    internal const int MaximumImageBytes = 8 * 1024 * 1024;
    internal const int MaximumTotalImageBytes = 32 * 1024 * 1024;
    private readonly IReadOnlyList<string> roots;
    private readonly Func<byte[], byte[], CancellationToken, Task<bool>> sameCover, higherCover;
    private readonly Func<Uri, CancellationToken, Task<byte[]?>>? download;

    public AppleMusicCachedArtworkResolver() : this(DefaultRoots()) { }
    internal AppleMusicCachedArtworkResolver(IReadOnlyList<string> roots,
        Func<byte[], byte[], CancellationToken, Task<bool>>? sameCover = null,
        Func<byte[], byte[], CancellationToken, Task<bool>>? higherCover = null,
        Func<Uri, CancellationToken, Task<byte[]?>>? download = null)
    {
        if (roots.Count > 3) throw new ArgumentException("At most three artwork caches may be inspected.");
        this.roots = roots.Select(Path.GetFullPath).ToArray();
        this.sameCover = sameCover ?? AppleMusicArtworkMatcher.IsSameCoverAsync;
        this.higherCover = higherCover ?? AppleMusicArtworkMatcher.IsHigherResolutionMatchAsync;
        this.download = download;
    }

    private static string[] DefaultRoots()
    {
        var agent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "AppleInc.AppleMusicWin_nzyj5cx40ttqa", "LocalCache", "Local", "Apple", "AMPLibraryAgent");
        var library = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "Apple Music", "Apple Music Library.musiclibrary");
        return [library, Path.Combine(agent, "Store_1"), Path.Combine(agent, "Radio_2")];
    }

    public async Task<AppleMusicArtworkResult?> ResolveAsync(AppleMusicArtworkRequest request, CancellationToken token)
    {
        if (!AppleMusicArtworkEnhancer.IsAppleMusicSource(request.Track.SourceId) ||
            request.SystemArtwork is not { Length: > 0 and <= MaximumImageBytes } system ||
            string.IsNullOrWhiteSpace(request.BindingKey)) return null;
        try
        {
            // Do not keep a SQLite connection across image work/network requests.
            // mode=ro respects the live WAL; copying only artwork.sqlite would not.
            var entries = await Task.Run(() => ReadEntries(token), token).ConfigureAwait(false);
            var matches = new List<Candidate>();
            var totalBytes = 0;
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var foundExactIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var path = ImagePath(entry.Root, entry.Row);
                if (path is null || !seenFiles.Add(path)) continue;
                var image = await ReadImageAsync(entry.Root, path, MaximumTotalImageBytes - totalBytes, token).ConfigureAwait(false);
                if (image is null) continue;
                totalBytes += image.Length;
                var exact = image.AsSpan().SequenceEqual(system);
                if (exact) foundExactIds.Add(entry.Row.ArtworkId);
                else
                {
                    // Once an exact ID is known, unrelated approximations are
                    // irrelevant; avoid decoding every cached album again.
                    if (foundExactIds.Count > 0 && !foundExactIds.Contains(entry.Row.ArtworkId)) continue;
                    if (!await sameCover(system, image, token).ConfigureAwait(false)) continue;
                }
                var hash = Convert.ToHexString(SHA256.HashData(image));
                matches.Add(new(entry.Root, path, entry.Row, hash, exact));
            }
            if (matches.Count == 0) return null;
            // The player's original bytes establish a stronger correspondence
            // than a visual approximation. Keep only those exact artwork IDs.
            var exactIds = matches.Where(c => c.Exact).Select(c => c.Row.ArtworkId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (exactIds.Count > 0) matches.RemoveAll(c => !exactIds.Contains(c.Row.ArtworkId));
            // Multiple size variants of one artwork are expected. Different IDs
            // with byte-identical pictures are duplicate cache entries; any other
            // competing identity is ambiguous, so retain the system artwork.
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { matches[0].Row.ArtworkId };
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            bool joined;
            do
            {
                foreach (var match in matches.Where(c => identities.Contains(c.Row.ArtworkId))) hashes.Add(match.Hash);
                joined = false;
                foreach (var match in matches.Where(c => hashes.Contains(c.Hash))) joined |= identities.Add(match.Row.ArtworkId);
            } while (joined);
            if (matches.Any(c => !identities.Contains(c.Row.ArtworkId))) return null;
            var ordered = matches.OrderByDescending(c => c.Row.Width * c.Row.Height).ToArray();
            foreach (var candidate in ordered)
            {
                // The scan retains only hashes/paths. Reopen one candidate so no
                // collection of source images is retained alongside the thumbnail.
                var bytes = await ReadImageAsync(candidate.Root, candidate.Path, MaximumTotalImageBytes - totalBytes, token).ConfigureAwait(false);
                if (bytes is null) continue;
                totalBytes += bytes.Length;
                if (Convert.ToHexString(SHA256.HashData(bytes)) != candidate.Hash) return null;
                if (await higherCover(system, bytes, token).ConfigureAwait(false))
                    return new(bytes, "Apple Music 本机封面缓存");
            }

            // A network request is permitted only after a local cached picture
            // has established the exact visual correspondence to the player.
            var uris = ordered.Select(c => LargerImageUri(c.Row.Location, c.Row.LocationType))
                .OfType<Uri>().Distinct().ToArray();
            if (uris.Length != 1) return null;
            byte[]? downloaded;
            if (download is not null) downloaded = await download(uris[0], token).ConfigureAwait(false);
            else
            {
                using var downloader = new AppleCdnArtworkDownloader();
                downloaded = await downloader.DownloadAsync(uris[0], token).ConfigureAwait(false);
            }
            if (downloaded is null || downloaded.Length is 0 or > MaximumImageBytes ||
                !await higherCover(system, downloaded, token).ConfigureAwait(false)) return null;
            return new(downloaded, "Apple Music 高清封面（缓存地址）");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private IReadOnlyList<CacheEntry> ReadEntries(CancellationToken token)
    {
        var entries = new List<CacheEntry>();
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count == MaximumCandidates) break;
            var database = Path.Combine(root, "artwork.sqlite");
            if (!File.Exists(database)) continue;
            if (!IsSafePath(root, database)) throw new InvalidDataException("Unsafe artwork-cache path.");
            var size = new FileInfo(database).Length;
            if (size is <= 0 or > 8 * 1024 * 1024) throw new InvalidDataException("Artwork database exceeds its limit.");
            var wal = database + "-wal";
            if (File.Exists(wal) && (!IsSafePath(root, wal) || new FileInfo(wal).Length > 8 * 1024 * 1024))
                throw new InvalidDataException("Artwork-cache WAL exceeds its limit.");
            using var cache = new WindowsReadOnlySqlite(database, token);
            entries.AddRange(cache.ArtworkRows(MaximumCandidates - entries.Count, token).Select(row => new CacheEntry(root, row)));
        }
        return entries;
    }

    internal static string? ImagePath(string root, ArtworkCacheRow row)
    {
        if (!Guid.TryParseExact(row.ArtworkId, "D", out _) || row.SizeKind is < 0 or > 32 || row.Status != 1 ||
            row.Width is <= 0 or > 8192 || row.Height is <= 0 or > 8192 || row.Width * row.Height > 32_000_000) return null;
        var extension = row.Extension.ToLowerInvariant();
        if (extension is not ("jpg" or "jpeg" or "png" or "webp")) return null;
        var path = Path.Combine(root, "artwork", row.ArtworkId + "_sk" + row.SizeKind.ToString(CultureInfo.InvariantCulture) + "." + extension);
        return IsSafePath(root, path) ? path : null;
    }

    private static bool IsSafePath(string root, string path)
    {
        var allowed = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) return false;
        // Reject symlinks/junctions at every existing ancestor, not just the file.
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static async Task<byte[]?> ReadImageAsync(string root, string path, int remaining, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        var size = info.Length;
        if (size is <= 0 or > MaximumImageBytes) return null;
        if (size > remaining) throw new InvalidDataException("Artwork image budget exhausted.");
        var modified = info.LastWriteTimeUtc;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (!IsSafePath(root, path) || stream.Length != size) return null;
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        info.Refresh();
        return info.Exists && info.Length == size && info.LastWriteTimeUtc == modified ? bytes : null;
    }

    internal static Uri? LargerImageUri(string location, long locationType = 2)
    {
        // Observed in the current MyMusic library: type 4 is a structured
        // MusicNNN/v4/xx/xx/xx/GUID/image.jpg asset, not a URL or catalogue ID.
        // Construct only this exact image asset under the fixed Apple CDN.
        if (locationType == 4)
        {
            if (location.Length > 512 || location.Contains("..", StringComparison.Ordinal) || !Regex.IsMatch(location,
                @"^Music[0-9]{1,4}/v4/(?:[a-fA-F0-9]{2}/){3}[a-fA-F0-9]{8}-(?:[a-fA-F0-9]{4}-){3}[a-fA-F0-9]{12}/[A-Za-z0-9._-]{1,200}\.(?:jpg|jpeg|png|webp)$",
                RegexOptions.CultureInvariant)) return null;
            var expanded = new Uri("https://is1-ssl.mzstatic.com/image/thumb/" + location + "/2048x2048bb.jpg");
            return AppleCdnArtworkDownloader.IsAllowedUri(expanded) ? expanded : null;
        }
        if (locationType != 2) return null;
        if (location.Length is 0 or > 4096 || !Uri.TryCreate(location, UriKind.Absolute, out var uri) ||
            !AppleCdnArtworkDownloader.IsAllowedUri(uri) || uri.Query.Length > 0) return null;
        // Only the observed thumbnail dimensions are changed; never invent a
        // catalogue request, query parameter, image path or authentication data.
        var match = Regex.Match(uri.AbsolutePath, @"/(?<w>[1-9][0-9]{0,4})x(?<h>[1-9][0-9]{0,4})(?<suffix>bb\.(?:jpg|jpeg|png|webp))$", RegexOptions.CultureInvariant);
        if (!match.Success || !uri.AbsolutePath.StartsWith("/image/thumb/", StringComparison.Ordinal)) return null;
        var width = int.Parse(match.Groups["w"].Value, CultureInfo.InvariantCulture);
        var height = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var scale = 2048d / Math.Max(width, height);
        if (scale <= 1) return uri;
        var tail = Math.Max(1, (int)Math.Round(width * scale)) + "x" + Math.Max(1, (int)Math.Round(height * scale)) + match.Groups["suffix"].Value;
        var builder = new UriBuilder(uri) { Path = uri.AbsolutePath[..(match.Index + 1)] + tail };
        return AppleCdnArtworkDownloader.IsAllowedUri(builder.Uri) ? builder.Uri : null;
    }

    private sealed record CacheEntry(string Root, ArtworkCacheRow Row);
    private sealed record Candidate(string Root, string Path, ArtworkCacheRow Row, string Hash, bool Exact);
}
