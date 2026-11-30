using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using MiPlay.Windows.Media;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media.Tests;

public sealed class AppleCdnDownloaderTests
{
    [Theory]
    [InlineData("http://is1-ssl.mzstatic.com/image/a.jpg")]
    [InlineData("https://mzstatic.com/image/a.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com.evil.test/image/a.jpg")]
    [InlineData("https://user:password@is1-ssl.mzstatic.com/image/a.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com:444/image/a.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com/catalog/a.jpg")]
    [InlineData("https://is1-ssl.mzstatic.com/image/a.jpg#secret")]
    public async Task InvalidDestinationsNeverReachTheNetwork(string address)
    {
        var handler = new Handler((_, _) => throw new Exception("Unexpected network request"));
        using var downloader = new AppleCdnArtworkDownloader(handler, (_, _) => Task.FromResult(true));
        Assert.Null(await downloader.DownloadAsync(new(address), CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ValidImageIsReturnedAfterValidationWithoutAuthenticationHeaders()
    {
        byte[] data = [1, 2, 3]; var validations = 0;
        var handler = new Handler((request, _) =>
        {
            Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(Image(data));
        });
        using var downloader = new AppleCdnArtworkDownloader(handler, (bytes, _) =>
        { Assert.Equal(data, bytes); validations++; return Task.FromResult(true); });
        Assert.Equal(data, await downloader.DownloadAsync(Allowed, CancellationToken.None));
        Assert.Equal(1, validations);
    }

    [Fact]
    public async Task EveryRedirectIsValidatedAndAtMostThreeAreFollowed()
    {
        var forbidden = new Handler((_, _) => Task.FromResult(Redirect(new("https://other.test/image/cover.jpg"))));
        using (var downloader = new AppleCdnArtworkDownloader(forbidden, (_, _) => Task.FromResult(true)))
            Assert.Null(await downloader.DownloadAsync(Allowed, CancellationToken.None));
        Assert.Equal(1, forbidden.Calls);
        var bounded = new Handler((_, _) => Task.FromResult(Redirect(new("/image/again.jpg", UriKind.Relative))));
        using (var downloader = new AppleCdnArtworkDownloader(bounded, (_, _) => Task.FromResult(true)))
            Assert.Null(await downloader.DownloadAsync(Allowed, CancellationToken.None));
        Assert.Equal(4, bounded.Calls);
        var valid = new Handler((request, _) => Task.FromResult(request.RequestUri == Allowed
            ? Redirect(new("https://is2-ssl.mzstatic.com/image/cover.jpg")) : Image([4])));
        using (var downloader = new AppleCdnArtworkDownloader(valid, (_, _) => Task.FromResult(true)))
            Assert.Equal(new byte[] { 4 }, await downloader.DownloadAsync(Allowed, CancellationToken.None));
        Assert.Equal(2, valid.Calls);
    }

    [Fact]
    public async Task UntrustedContentAndDeclaredOrStreamingOversizeAreRejected()
    {
        var declared = Image([1]); declared.Content.Headers.ContentLength = WindowsArtworkEncoder.MaximumSourceBytes + 1;
        var body = new RepeatingStream(WindowsArtworkEncoder.MaximumSourceBytes + 100_000);
        var streamed = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        streamed.Content.Headers.ContentType = new("image/jpeg");
        var wrongType = Image([2]); wrongType.Content.Headers.ContentType = new("text/html");
        foreach (var response in new[] { declared, streamed, wrongType })
        {
            using var downloader = new AppleCdnArtworkDownloader(new Handler((_, _) => Task.FromResult(response)), (_, _) => Task.FromResult(true));
            Assert.Null(await downloader.DownloadAsync(Allowed, CancellationToken.None));
        }
        Assert.InRange(body.ReadBytes, 1, WindowsArtworkEncoder.MaximumSourceBytes + 32 * 1024);
        using var rejected = new AppleCdnArtworkDownloader(new Handler((_, _) => Task.FromResult(Image([1]))), (_, _) => Task.FromResult(false));
        Assert.Null(await rejected.DownloadAsync(Allowed, CancellationToken.None));
        using var malformed = new AppleCdnArtworkDownloader(new Handler((_, _) => Task.FromResult(Image([1, 2, 3]))));
        Assert.Null(await malformed.DownloadAsync(Allowed, CancellationToken.None));
    }

    [Fact]
    public async Task DeadlineIsSharedAndCallerCancellationIsPreserved()
    {
        using var downloader = new AppleCdnArtworkDownloader(new Handler(async (_, token) =>
        { await Task.Delay(5000, token); return Image([1]); }), (_, _) => Task.FromResult(true), TimeSpan.FromMilliseconds(40));
        Assert.Null(await downloader.DownloadAsync(Allowed, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(Allowed, cancellation.Token));
    }

    [Fact]
    public async Task DefaultValidatorAcceptsAnActualDecodedImageAndReturnsOriginalBytes()
    {
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 1, 1, 96, 96, [10, 20, 30, 255]);
        await encoder.FlushAsync(); output.Seek(0);
        var bytes = new byte[(int)output.Size]; using var stream = output.AsStreamForRead(); await stream.ReadExactlyAsync(bytes);
        using var downloader = new AppleCdnArtworkDownloader(new Handler((_, _) => Task.FromResult(Image(bytes))));
        Assert.Equal(bytes, await downloader.DownloadAsync(Allowed, CancellationToken.None));
    }

    private static Uri Allowed => new("https://is1-ssl.mzstatic.com/image/thumb/Music/cover/1000x1000bb.jpg");
    private static HttpResponseMessage Image(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg"); return response;
    }
    private static HttpResponseMessage Redirect(Uri location)
    { var result = new HttpResponseMessage(HttpStatusCode.Redirect); result.Headers.Location = location; return result; }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return respond(request, token); }
    }
    private sealed class RepeatingStream(int length) : Stream
    {
        public int ReadBytes;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => ReadBytes; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        { var read = Math.Min(count, length - ReadBytes); Array.Clear(buffer, offset, read); ReadBytes += read; return read; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); var read = Math.Min(buffer.Length, length - ReadBytes); buffer.Span[..read].Clear(); ReadBytes += read; return ValueTask.FromResult(read); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
