using System.Buffers.Binary;
using System.Runtime.InteropServices.WindowsRuntime;
using MiPlay.Windows.Media;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media.Tests;

public sealed class WebPArtworkTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(90)]
    [InlineData(100)]
    public async Task RealWebPEncoderProducesBoundedDecodableColors(int quality)
    {
        Assert.True(NativeWebP.IsAvailable, "The test package must contain the pinned native WebP codec.");
        var png = await PngAsync(512, 256);
        var result = await WindowsArtworkEncoder.EncodeAsync(png, new("WebP", 256, 48 * 1024, quality, false), CancellationToken.None);
        Assert.NotNull(result); Assert.True(NativeWebP.IsWebP(result.Bytes));
        Assert.DoesNotContain(" 0 KB", result.Summary);
        Assert.InRange(result.Bytes.Length, 1, 48 * 1024);
        var decoded = NativeWebP.Decode(result.Bytes, CancellationToken.None);
        Assert.NotNull(decoded); Assert.Equal(256, decoded.Width); Assert.Equal(128, decoded.Height);
        AssertColor(decoded, decoded.Width / 4, decoded.Height / 2, 20, 45, 220, 35);
        AssertColor(decoded, decoded.Width * 3 / 4, decoded.Height / 2, 210, 100, 25, 35);
    }

    [Fact]
    public async Task OriginalWebPIsByteIdenticalOnlyWhenPreservationConstraintsMatch()
    {
        var source = WebP(300, 150);
        var preserved = await WindowsArtworkEncoder.EncodeAsync(source, new("WebP", 1024, 256 * 1024, 90, true), CancellationToken.None);
        Assert.NotNull(preserved); Assert.Same(source, preserved.Bytes); Assert.Contains("原图直传", preserved.Summary);
        var resized = await WindowsArtworkEncoder.EncodeAsync(source, new("WebP", 256, 48 * 1024, 90, true), CancellationToken.None);
        Assert.NotNull(resized); Assert.NotEqual(source, resized.Bytes); Assert.DoesNotContain("原图直传", resized.Summary);
        var decoded = NativeWebP.Decode(resized.Bytes, CancellationToken.None);
        Assert.NotNull(decoded); Assert.Equal(256, decoded.Width); Assert.Equal(128, decoded.Height);
    }

    [Theory]
    [InlineData("JPEG")]
    [InlineData("PNG")]
    public async Task BundledDecodeConvertsWebPToWindowsFormatsWithoutAnOsWebPDecoder(string format)
    {
        var source = WebP(320, 160);
        var result = await WindowsArtworkEncoder.EncodeAsync(source, new(format, 256, 48 * 1024, 90, true), CancellationToken.None);
        Assert.NotNull(result);
        var decoded = await DecodeWindowsAsync(result.Bytes);
        Assert.Equal(format == "PNG" ? BitmapDecoder.PngDecoderId : BitmapDecoder.JpegDecoderId, decoded.Codec);
        Assert.Equal(256u, decoded.Width); Assert.Equal(128u, decoded.Height);
        Assert.InRange(decoded.Pixels[(64 * 256 + 64) * 4 + 2], (byte)195, (byte)245);
    }

    [Fact]
    public async Task LocalDisplayPreviewIsSmallPngAndKeepsTheProtocolImageWebP()
    {
        var source = WebP(512, 256);
        var preview = await WindowsArtworkEncoder.CreateDisplayPreviewAsync(source, CancellationToken.None);
        Assert.NotNull(preview); Assert.False(NativeWebP.IsWebP(preview));
        var decoded = await DecodeWindowsAsync(preview);
        Assert.Equal(BitmapDecoder.PngDecoderId, decoded.Codec);
        Assert.Equal(256u, decoded.Width); Assert.Equal(128u, decoded.Height);
        Assert.InRange(decoded.Pixels[(64 * 256 + 64) * 4 + 2], (byte)195, (byte)245);
        Assert.True(NativeWebP.IsWebP(source));
        var png = await PngAsync(64, 32);
        Assert.Same(png, await WindowsArtworkEncoder.CreateDisplayPreviewAsync(png, CancellationToken.None));
    }

    [Fact]
    public async Task MissingCodecFallsBackToActualJpegAndPreservesThePreference()
    {
        var source = await PngAsync(128, 64);
        var result = await WindowsArtworkEncoder.EncodeAsync(source, new("WebP", 256, 48 * 1024, 100, true), CancellationToken.None,
            webpAvailable: false);
        Assert.NotNull(result); Assert.Contains("已回退 JPEG", result.Summary);
        Assert.Equal(BitmapDecoder.JpegDecoderId, (await DecodeWindowsAsync(result.Bytes)).Codec);
        var path = Path.Combine(Path.GetTempPath(), "miplay-webp-pref-" + Guid.NewGuid().ToString("N"));
        try
        {
            var preferences = new MediaPreferences(path, () => false) { ArtworkFormat = "WebP" };
            Assert.DoesNotContain("WebP", preferences.AvailableFormats);
            Assert.Equal("WebP", new MediaPreferences(path, () => false).ArtworkFormat);
            Assert.Contains("WebP", new MediaPreferences(path, () => true).AvailableFormats);
            Assert.Equal("JPEG", new MediaPreferences(path + "-unused", () => true).ArtworkFormat);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task MalformedAnimatedRotatedAndExcessiveImagesAreRejected()
    {
        var valid = WebP(64, 32);
        var truncated = valid[..^2];
        Assert.Null(NativeWebP.Decode(truncated, CancellationToken.None));
        Assert.Null(await WindowsArtworkEncoder.EncodeAsync(truncated, new("WebP", 256, 48 * 1024, 90, true), CancellationToken.None));
        Assert.Null(await WindowsArtworkEncoder.EncodeAsync(new byte[WindowsArtworkEncoder.MaximumSourceBytes + 1],
            new("WebP", 256, 48 * 1024, 90, true), CancellationToken.None));
        var animation = Extended(valid, "ANIM", new byte[6], 2);
        Assert.Null(NativeWebP.Decode(animation, CancellationToken.None));
        byte[] exif = [0x49, 0x49, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        var rotated = Extended(valid, "EXIF", exif, 8);
        Assert.Null(NativeWebP.Decode(rotated, CancellationToken.None));
        exif[18] = 1;
        Assert.NotNull(NativeWebP.Decode(Extended(valid, "EXIF", exif, 8), CancellationToken.None));
        Assert.Null(NativeWebP.Decode(AppendChunk(rotated, "EXIF", exif), CancellationToken.None));
        Assert.Null(NativeWebP.Decode(AppendChunk(Extended(valid, "JUNK", [], 0), "VP8X", new byte[10]), CancellationToken.None));
        var oversized = Extended(valid, "JUNK", [], 0);
        // VP8X canvas: 10,000 x 10,000, beyond the 64-million-pixel allocation gate.
        Write24(oversized.AsSpan(24, 3), 9999); Write24(oversized.AsSpan(27, 3), 9999);
        Assert.Null(NativeWebP.Decode(oversized, CancellationToken.None));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => NativeWebP.Decode(valid, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsArtworkEncoder.EncodeAsync(valid,
            new("WebP", 256, 48 * 1024, 90, true), cancellation.Token));
    }

    private static void Write24(Span<byte> destination, int value)
    { destination[0] = (byte)value; destination[1] = (byte)(value >> 8); destination[2] = (byte)(value >> 16); }
    private static byte[] AppendChunk(byte[] source, string tag, byte[] payload)
    {
        var result = new byte[source.Length + 8 + payload.Length + (payload.Length & 1)];
        source.CopyTo(result, 0); System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(result, source.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(source.Length + 4), (uint)payload.Length);
        payload.CopyTo(result, source.Length + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)result.Length - 8);
        return result;
    }
    private static byte[] Extended(byte[] source, string tag, byte[] payload, byte flags)
    {
        var decoded = NativeWebP.Decode(source, CancellationToken.None)!;
        var extended = new byte[10]; extended[0] = flags;
        Write24(extended.AsSpan(4), decoded.Width - 1); Write24(extended.AsSpan(7), decoded.Height - 1);
        var result = new byte[source.Length + 18 + 8 + payload.Length + (payload.Length & 1)];
        source.AsSpan(0, 12).CopyTo(result);
        "VP8X"u8.CopyTo(result.AsSpan(12)); BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16), 10);
        extended.CopyTo(result, 20); source.AsSpan(12).CopyTo(result.AsSpan(30));
        var offset = source.Length + 18;
        System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(result, offset);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset + 4), (uint)payload.Length);
        payload.CopyTo(result, offset + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)result.Length - 8);
        return result;
    }
    private static byte[] WebP(int width, int height) =>
        NativeWebP.Encode(Pixels(width, height), width, height, 95, CancellationToken.None)
        ?? throw new InvalidOperationException("Pinned native WebP encoder is unavailable.");
    private static byte[] Pixels(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var index = (y * width + x) * 4;
                pixels[index] = (byte)(x < width / 2 ? 20 : 210);
                pixels[index + 1] = (byte)(x < width / 2 ? 45 : 100);
                pixels[index + 2] = (byte)(x < width / 2 ? 220 : 25); pixels[index + 3] = 255;
            }
        return pixels;
    }
    private static async Task<byte[]> PngAsync(uint width, uint height)
    {
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, Pixels((int)width, (int)height));
        await encoder.FlushAsync(); output.Seek(0);
        var bytes = new byte[(int)output.Size]; using var stream = output.AsStreamForRead(); await stream.ReadExactlyAsync(bytes);
        return bytes;
    }
    private static async Task<(Guid Codec, uint Width, uint Height, byte[] Pixels)> DecodeWindowsAsync(byte[] bytes)
    {
        using var input = new InMemoryRandomAccessStream(); await input.WriteAsync(bytes.AsBuffer()); input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return (decoder.DecoderInformation.CodecId, decoder.PixelWidth, decoder.PixelHeight, data.DetachPixelData());
    }
    private static void AssertColor(WebPPixels image, int x, int y, byte blue, byte green, byte red, int tolerance)
    {
        var index = (y * image.Width + x) * 4;
        Assert.InRange(Math.Abs(image.Bgra[index] - blue), 0, tolerance);
        Assert.InRange(Math.Abs(image.Bgra[index + 1] - green), 0, tolerance);
        Assert.InRange(Math.Abs(image.Bgra[index + 2] - red), 0, tolerance);
    }
}
