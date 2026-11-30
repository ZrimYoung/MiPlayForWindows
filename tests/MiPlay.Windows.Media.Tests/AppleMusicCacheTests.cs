using System.Runtime.InteropServices;
using MiPlay.Windows.Media;

namespace MiPlay.Windows.Media.Tests;

public sealed class AppleMusicCacheTests
{
    private static readonly AppleMusicArtworkRequest Request = new(
        new("AppleMusic.exe", "Synthetic title", "Synthetic artist", "Synthetic album", 120), [7], "binding");

    [Fact]
    public async Task ObservedSchemaAndCommittedWalAreReadWithoutChangingDatabaseFiles()
    {
        using var fixture = new CacheFixture(wal: true);
        fixture.Add(Guid.NewGuid().ToString(), [1, 2, 3], 800);
        var databaseBefore = SharedRead(fixture.Database);
        var walBefore = SharedRead(fixture.Database + "-wal");
        var resolver = fixture.Resolver();
        var result = await resolver.ResolveAsync(Request, default);
        Assert.NotNull(result);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Bytes);
        Assert.Equal("Apple Music 本机封面缓存", result.Origin);
        Assert.Equal(databaseBefore, SharedRead(fixture.Database));
        Assert.Equal(walBefore, SharedRead(fixture.Database + "-wal"));
    }

    [Fact]
    public async Task UnknownSchemaFailsClosedAndCandidateScanIsBounded()
    {
        using var malformed = new CacheFixture();
        malformed.Execute("DROP TABLE cache_items");
        Assert.Null(await malformed.Resolver().ResolveAsync(Request, default));
        using var crowded = new CacheFixture();
        for (var i = 0; i < 129; i++) crowded.Add(Guid.NewGuid().ToString(), [1, (byte)i], 800);
        var compared = 0;
        Assert.Null(await crowded.Resolver(same: (_, _, _) => { compared++; return Task.FromResult(true); }).ResolveAsync(Request, default));
        Assert.Equal(128, compared);
    }

    [Fact]
    public async Task DifferentMatchingArtworkIdentitiesAreAmbiguousAndNeverDownload()
    {
        using var fixture = new CacheFixture();
        fixture.Add(Guid.NewGuid().ToString(), [1], 800);
        fixture.Add(Guid.NewGuid().ToString(), [2], 800);
        var downloaded = false;
        var resolver = fixture.Resolver(download: (_, _) => { downloaded = true; return Task.FromResult<byte[]?>([3]); });
        Assert.Null(await resolver.ResolveAsync(Request, default));
        Assert.False(downloaded);
    }

    [Fact]
    public async Task SameArtworkVariantsChooseTheHighestAndByteIdenticalDuplicatesAreSafe()
    {
        using var fixture = new CacheFixture();
        var id = Guid.NewGuid().ToString();
        fixture.Add(id, [1], 400, 1);
        fixture.Add(id, [2], 800, 2);
        fixture.Add(Guid.NewGuid().ToString(), [2], 800, 1);
        Assert.Equal(new byte[] { 2 }, (await fixture.Resolver().ResolveAsync(Request, default))?.Bytes);
    }

    [Fact]
    public async Task ExactCurrentBytesTakePriorityOverUnrelatedApproximateMatches()
    {
        using var fixture = new CacheFixture();
        var current = Guid.NewGuid().ToString();
        fixture.Add(current, [7], 400);
        fixture.Add(current, [9], 1200, 2);
        fixture.Add(Guid.NewGuid().ToString(), [3], 1200);
        var result = await fixture.Resolver().ResolveAsync(Request, default);
        Assert.Equal(new byte[] { 9 }, result?.Bytes);
    }

    [Fact]
    public async Task DownloadRequiresALocalPictureMatchAndRechecksLargerPicture()
    {
        using var fixture = new CacheFixture();
        fixture.Add(Guid.NewGuid().ToString(), [1], 800);
        Uri? observed = null;
        var resolver = fixture.Resolver(higher: (_, candidate, _) => Task.FromResult(candidate[0] == 9),
            download: (uri, _) => { observed = uri; return Task.FromResult<byte[]?>([9]); });
        var result = await resolver.ResolveAsync(Request, default);
        Assert.Equal("2048x2048bb.jpg", observed?.Segments.Last());
        Assert.Equal("Apple Music 高清封面（缓存地址）", result?.Origin);
        var noMatch = fixture.Resolver(same: (_, _, _) => Task.FromResult(false),
            download: (_, _) => throw new Xunit.Sdk.XunitException("Unmatched cache must not fetch any URL"));
        Assert.Null(await noMatch.ResolveAsync(Request, default));
        var wrongDownloadedImage = fixture.Resolver(higher: (_, _, _) => Task.FromResult(false), download: (_, _) => Task.FromResult<byte[]?>([8]));
        Assert.Null(await wrongDownloadedImage.ResolveAsync(Request, default));
    }

    [Theory]
    [InlineData("http://is1-ssl.mzstatic.com/image/thumb/example/800x800bb.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com.evil.invalid/image/thumb/example/800x800bb.jpg")]
    [InlineData("https://user:secret@is1-ssl.mzstatic.com/image/thumb/example/800x800bb.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com/image/thumb/example/800x800bb.jpg?token=private")]
    [InlineData("https://is1-ssl.mzstatic.com/image/thumb/example/arbitrary.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com/image/thumb/example/1426x800mv.jpg")]
    public void OnlyVerifiedArtworkCdnDimensionSuffixesCanBeExpanded(string location) =>
        Assert.Null(AppleMusicCachedArtworkResolver.LargerImageUri(location));

    [Fact]
    public void ObservedRelativeMusicAssetUsesFixedImageOriginAndRejectsOtherPaths()
    {
        const string path = "Music211/v4/ab/cd/ef/12345678-1234-1234-1234-123456789abc/fixture.rgb.jpg";
        var uri = AppleMusicCachedArtworkResolver.LargerImageUri(path, 4);
        Assert.Equal("https://is1-ssl.mzstatic.com/image/thumb/" + path + "/2048x2048bb.jpg", uri?.AbsoluteUri);
        Assert.Null(AppleMusicCachedArtworkResolver.LargerImageUri("../" + path, 4));
        Assert.Null(AppleMusicCachedArtworkResolver.LargerImageUri(path + "?auth=private", 4));
        Assert.Null(AppleMusicCachedArtworkResolver.LargerImageUri("https://untrusted.invalid/" + path, 4));
        Assert.Null(AppleMusicCachedArtworkResolver.LargerImageUri(path, 99));
    }

    [Fact]
    public void CacheFileNamesCannotEscapeTheObservedArtworkDirectory()
    {
        using var fixture = new CacheFixture();
        var row = new ArtworkCacheRow("../escape", 1, "jpeg", 800, 800, 1, 2, "");
        Assert.Null(AppleMusicCachedArtworkResolver.ImagePath(fixture.Root, row));
        Assert.Null(AppleMusicCachedArtworkResolver.ImagePath(fixture.Root, row with { ArtworkId = Guid.NewGuid().ToString(), Extension = "../private" }));
    }

    [Fact]
    public async Task UnsupportedSourceMissingSystemPictureAndCancellationDoNotReadCache()
    {
        using var fixture = new CacheFixture();
        Assert.Null(await fixture.Resolver().ResolveAsync(Request with { SystemArtwork = null }, default));
        Assert.Null(await fixture.Resolver().ResolveAsync(Request with { Track = Request.Track with { SourceId = "Other.exe" } }, default));
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Resolver().ResolveAsync(Request, canceled.Token));
    }

    private sealed class CacheFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "miplay-artwork-fixture-" + Guid.NewGuid().ToString("N"));
        internal string Database => Path.Combine(Root, "artwork.sqlite");
        private nint connection;
        internal CacheFixture(bool wal = false)
        {
            Directory.CreateDirectory(Path.Combine(Root, "artwork"));
            Assert.Equal(0, sqlite3_open_v2(Database, out connection, 2 | 4, 0));
            if (wal) Execute("PRAGMA journal_mode=WAL;PRAGMA wal_autocheckpoint=0;");
            Execute("""
                CREATE TABLE artwork_source(artwork_id TEXT PRIMARY KEY,aspect INTEGER,location_type INTEGER NOT NULL,location TEXT NOT NULL);
                CREATE TABLE cache_items(artwork_id TEXT NOT NULL,size_kind INTEGER NOT NULL,extension TEXT,image_hash TEXT,width INTEGER,height INTEGER,status INTEGER NOT NULL,PRIMARY KEY(artwork_id,size_kind));
                CREATE TABLE item_to_artwork(item_id INTEGER PRIMARY KEY,source_kind INTEGER NOT NULL,remote_id INTEGER,artwork_id TEXT NOT NULL);
                """);
        }
        internal void Add(string id, byte[] bytes, int edge, int kind = 1)
        {
            // All values here are generated test constants, never player input.
            Execute($"INSERT OR IGNORE INTO artwork_source VALUES('{id}',0,2,'https://is1-ssl.mzstatic.com/image/thumb/fixture/800x800bb.jpg');" +
                $"INSERT INTO cache_items VALUES('{id}',{kind},'jpeg','fixture',{edge},{edge},1);");
            File.WriteAllBytes(Path.Combine(Root, "artwork", id + "_sk" + kind + ".jpeg"), bytes);
        }
        internal void Execute(string sql)
        {
            var result = sqlite3_exec(connection, sql, 0, 0, out var error);
            if (error != 0) sqlite3_free(error);
            Assert.Equal(0, result);
        }
        internal AppleMusicCachedArtworkResolver Resolver(
            Func<byte[], byte[], CancellationToken, Task<bool>>? same = null,
            Func<byte[], byte[], CancellationToken, Task<bool>>? higher = null,
            Func<Uri, CancellationToken, Task<byte[]?>>? download = null) =>
            new([Root], same ?? ((_, _, _) => Task.FromResult(true)), higher ?? ((_, _, _) => Task.FromResult(true)), download);
        public void Dispose()
        {
            sqlite3_close_v2(connection); connection = 0;
            var resolved = Path.GetFullPath(Root);
            var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!resolved.StartsWith(temporary + "miplay-artwork-fixture-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to clean outside the fixture directory.");
            Directory.Delete(Root, recursive: true);
        }
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint context, out nint error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(nint db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(nint pointer);
    }

    private static byte[] SharedRead(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
    }
}
