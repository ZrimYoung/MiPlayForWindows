using System.Net;

namespace MiPlay.Windows.Media;

/// <summary>Image URLs only: no catalog, cookies, credentials or unchecked redirects.</summary>
internal sealed class AppleCdnArtworkDownloader : IDisposable
{
    private readonly HttpClient client;
    private readonly Func<byte[], CancellationToken, Task<bool>> validateImage;
    private readonly TimeSpan deadline;
    public AppleCdnArtworkDownloader(HttpMessageHandler? handler = null,
        Func<byte[], CancellationToken, Task<bool>>? validateImage = null, TimeSpan? deadline = null)
    {
        client = new(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, Credentials = null,
            DefaultProxyCredentials = null, PreAuthenticate = false, AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = Timeout.InfiniteTimeSpan };
        this.validateImage = validateImage ?? ValidateAsync;
        this.deadline = deadline is { } requested && requested > TimeSpan.Zero && requested <= TimeSpan.FromSeconds(15)
            ? requested : TimeSpan.FromSeconds(15);
    }

    public static bool IsAllowedUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= 8192 &&
        uri.IdnHost.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/image/", StringComparison.Ordinal) && uri.Fragment.Length == 0;

    public async Task<byte[]?> DownloadAsync(Uri uri, CancellationToken token)
    {
        if (!IsAllowedUri(uri)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(deadline);
        try
        {
            for (var redirects = 0; redirects <= 3; redirects++)
            {
                if (!IsAllowedUri(uri)) return null;
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Accept.ParseAdd("image/*");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                    HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (redirects == 3 || response.Headers.Location is not { } location) return null;
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is 0 or > WindowsArtworkEncoder.MaximumSourceBytes ||
                    response.Content.Headers.ContentType?.MediaType is not { } mediaType || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var output = new MemoryStream();
                var buffer = new byte[32 * 1024];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (output.Length + read > WindowsArtworkEncoder.MaximumSourceBytes) return null;
                    output.Write(buffer, 0, read);
                }
                if (output.Length == 0) return null;
                var bytes = output.ToArray();
                return await validateImage(bytes, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false) ? bytes : null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or ArgumentException) { }
        return null;
    }

    private static async Task<bool> ValidateAsync(byte[] bytes, CancellationToken token) =>
        await WindowsArtworkEncoder.EncodeAsync(bytes, new("PNG", 256, 1024 * 1024, 90, false), token).ConfigureAwait(false) is not null;
    public void Dispose() => client.Dispose();
}
