using System.Runtime.InteropServices.WindowsRuntime;
using MiPlay.Windows.Media;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media.Tests;

public sealed class ArtworkMatcherTests
{
    [Fact]
    public async Task RecognizesSamePictureAtLargerResolutionAndAfterJpegEncoding()
    {
        var small = await ImageAsync(128, 128);
        var large = await ImageAsync(768, 768);
        var jpeg = await WindowsArtworkEncoder.EncodeAsync(large, new("JPEG", 1024, 1024 * 1024, 95, false), CancellationToken.None);
        Assert.NotNull(jpeg);
        Assert.True(await AppleMusicArtworkMatcher.IsSameCoverAsync(small, jpeg.Bytes, CancellationToken.None));
        Assert.True(await AppleMusicArtworkMatcher.IsHigherResolutionMatchAsync(small, jpeg.Bytes, CancellationToken.None));
        Assert.False(await AppleMusicArtworkMatcher.IsHigherResolutionMatchAsync(large, small, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsSpatiallyDifferentArtworkSmallEditionBannerAndFlatPlaceholders()
    {
        var original = await ImageAsync(128, 128);
        Assert.False(await AppleMusicArtworkMatcher.IsSameCoverAsync(original, await ImageAsync(512, 512, variant: 1), CancellationToken.None));
        Assert.False(await AppleMusicArtworkMatcher.IsSameCoverAsync(original, await ImageAsync(512, 512, variant: 2), CancellationToken.None));
        var flat = await ImageAsync(128, 128, variant: 3);
        Assert.False(await AppleMusicArtworkMatcher.IsSameCoverAsync(flat, await ImageAsync(512, 512, variant: 3), CancellationToken.None));
        Assert.False(await AppleMusicArtworkMatcher.IsSameCoverAsync(original, await ImageAsync(512, 256), CancellationToken.None));
    }

    [Fact]
    public async Task WebpComparisonUsesOriginalDimensionsRatherThanDisplayPreviewDimensions()
    {
        var small = await ImageAsync(128, 128);
        var webp = await WindowsArtworkEncoder.EncodeAsync(await ImageAsync(512, 512),
            new("WebP", 512, 1024 * 1024, 100, false), CancellationToken.None);
        Assert.NotNull(webp);
        Assert.True(await AppleMusicArtworkMatcher.IsHigherResolutionMatchAsync(small, webp.Bytes, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidInputsFailClosedAndCancellationIsObserved()
    {
        var source = await ImageAsync(64, 64);
        Assert.False(await AppleMusicArtworkMatcher.IsSameCoverAsync(source, [1, 2, 3], CancellationToken.None));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppleMusicArtworkMatcher.IsSameCoverAsync(source, source, cancellation.Token));
    }

    private static async Task<byte[]> ImageAsync(uint width, uint height, int variant = 0)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var nx = (x + .5) / width; var ny = (y + .5) / height;
                if (variant == 1) nx = 1 - nx;
                var offset = (y * (int)width + x) * 4;
                pixels[offset] = (byte)(30 + nx * 160);
                pixels[offset + 1] = (byte)(40 + ny * 150);
                pixels[offset + 2] = (byte)(110 + Math.Sin(nx * Math.PI * 4) * 70);
                if (variant == 2 && nx > .1 && nx < .3 && ny < .12)
                    pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 250;
                if (variant == 3) pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 100;
                pixels[offset + 3] = 255;
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        var result = new byte[(int)stream.Size]; using var reader = stream.AsStreamForRead(); await reader.ReadExactlyAsync(result);
        return result;
    }
}
