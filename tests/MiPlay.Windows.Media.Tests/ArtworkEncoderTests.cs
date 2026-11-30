using System.Runtime.InteropServices.WindowsRuntime;
using MiPlay.Windows.Media;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media.Tests;

public sealed class ArtworkEncoderTests
{
    [Fact]
    public async Task PngCanPassThroughWithoutModification()
    {
        var source = await SyntheticPngAsync(64);
        var encoded = await WindowsArtworkEncoder.EncodeAsync(source, new("PNG", 1024, 256 * 1024, 90, true), CancellationToken.None);
        Assert.NotNull(encoded); Assert.Equal(source, encoded.Bytes); Assert.Contains("原图直传", encoded.Summary);
    }
    [Theory]
    [InlineData("JPEG")]
    [InlineData("PNG")]
    [InlineData("WebP")]
    public async Task NativeEncodingHonorsDimensionAndByteLimits(string format)
    {
        var source = await SyntheticPngAsync(512);
        var encoded = await WindowsArtworkEncoder.EncodeAsync(source, new(format, 256, 48 * 1024, 90, false), CancellationToken.None);
        Assert.NotNull(encoded); Assert.InRange(encoded.Bytes.Length, 1, 48 * 1024);
        if (format == "WebP")
        {
            var native = NativeWebP.Decode(encoded.Bytes, CancellationToken.None);
            Assert.NotNull(native); Assert.InRange(native.Width, 1, 256); Assert.InRange(native.Height, 1, 256);
            return;
        }
        using var stream = new InMemoryRandomAccessStream(); await stream.WriteAsync(encoded.Bytes.AsBuffer()); stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        Assert.True(decoder.PixelWidth <= 256 && decoder.PixelHeight <= 256);
        Assert.Equal(format == "PNG" ? BitmapDecoder.PngDecoderId : BitmapDecoder.JpegDecoderId, decoder.DecoderInformation.CodecId);
    }
    private static async Task<byte[]> SyntheticPngAsync(uint edge)
    {
        var pixels = new byte[edge * edge * 4];
        new Random(103).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, edge, edge, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        var result = new byte[(int)stream.Size]; using var reader = stream.AsStreamForRead(); await reader.ReadExactlyAsync(result); return result;
    }
}
