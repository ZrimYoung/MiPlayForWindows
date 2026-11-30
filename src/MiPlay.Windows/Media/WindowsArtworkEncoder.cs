using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Graphics.Imaging;
using global::Windows.Foundation;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media;

internal sealed record PreparedArtwork(byte[] Bytes, string Summary);

/// <summary>Uses bundled libwebp for WebP and Windows codecs for JPEG/PNG.</summary>
internal static class WindowsArtworkEncoder
{
    public const int MaximumSourceBytes = 8 * 1024 * 1024;
    public static async Task<byte[]?> ReadAsync(IRandomAccessStreamReference? reference, CancellationToken token)
    {
        if (reference is null) return null;
        using var input = await reference.OpenReadAsync().AsTask(token);
        if (input.Size == 0 || input.Size > MaximumSourceBytes) return null;
        var bytes = new byte[checked((int)input.Size)];
        using var stream = input.AsStreamForRead();
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public static async Task<PreparedArtwork?> EncodeAsync(byte[] source, ArtworkOptions options, CancellationToken token,
        bool? webpAvailable = null)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length is 0 or > MaximumSourceBytes) return null;
        try { return await EncodeCoreAsync(source, options, token, NativeWebP.IsAvailable && webpAvailable != false); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    public static async Task<byte[]?> CreateDisplayPreviewAsync(byte[] source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!NativeWebP.IsWebP(source)) return source;
        var result = await EncodeAsync(source, new("PNG", 256, 1024 * 1024, 90, false), token);
        return result?.Bytes;
    }

    private static async Task<PreparedArtwork?> EncodeCoreAsync(byte[] source, ArtworkOptions options, CancellationToken token, bool webpAvailable)
    {
        var fallback = options.Format == "WebP" && !webpAvailable;
        options = options with { Format = options.Format == "WebP" && webpAvailable ? "WebP" : options.Format == "PNG" ? "PNG" : "JPEG",
            MaxDimension = Math.Clamp(options.MaxDimension, 256, 2048), MaxBytes = Math.Clamp(options.MaxBytes, 48 * 1024, 1024 * 1024),
            Quality = Math.Clamp(options.Quality, 1, 100) };
        var suffix = fallback ? " · WebP 编码器不可用，已回退 JPEG" : "";
        using var input = new InMemoryRandomAccessStream();
        BitmapDecoder? decoder = null;
        WebPPixels? webp = null;
        uint width, height;
        bool sameFormat, normalSingleFrame;
        if (NativeWebP.IsWebP(source))
        {
            if (!webpAvailable) return null;
            webp = await Task.Run(() => NativeWebP.Decode(source, token), token);
            if (webp is null) return null;
            width = (uint)webp.Width; height = (uint)webp.Height;
            sameFormat = options.Format == "WebP"; normalSingleFrame = true;
        }
        else
        {
            await input.WriteAsync(source.AsBuffer()).AsTask(token); input.Seek(0);
            decoder = await BitmapDecoder.CreateAsync(input).AsTask(token);
            width = decoder.PixelWidth; height = decoder.PixelHeight;
            sameFormat = options.Format == "PNG" ? decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId
                : options.Format == "JPEG" && decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId;
            normalSingleFrame = decoder.FrameCount == 1 && await HasNormalOrientationAsync(decoder, token);
        }
        if (width == 0 || height == 0 || (ulong)width * height > 64_000_000) return null;
        if (options.PreserveOriginal && sameFormat && normalSingleFrame && source.Length <= options.MaxBytes &&
            Math.Max(width, height) <= options.MaxDimension)
            return new(source, $"{width}×{height} · {options.Format} · {SizeLabel(source.Length)} · 原图直传" + suffix);

        var maximum = (int)Math.Min(Math.Max(width, height), (uint)options.MaxDimension);
        var edges = new[] { maximum, 1024, 768, 512, 384, 256, 128, 64 }.Where(n => n <= maximum).Distinct();
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            var ratio = Math.Min(1, edge / (double)Math.Max(width, height));
            var transform = new BitmapTransform { ScaledWidth = Math.Max(1, (uint)Math.Round(width * ratio)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(height * ratio)), InterpolationMode = BitmapInterpolationMode.Fant };
            using var bitmap = webp is not null ? await ResizeWebPAsync(webp, transform, token)
                : await decoder!.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
            var qualities = options.Format == "PNG" ? new[] { options.Quality } : new[] { options.Quality, 80, 65, 50, 35 }.Where(n => n <= options.Quality).Distinct();
            foreach (var quality in qualities)
            {
                token.ThrowIfCancellationRequested();
                if (options.Format == "WebP")
                {
                    var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
                    bitmap.CopyToBuffer(pixels.AsBuffer());
                    for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
                    var encoded = await Task.Run(() => NativeWebP.Encode(pixels, bitmap.PixelWidth, bitmap.PixelHeight, quality, token), token);
                    if (encoded is not null && encoded.Length <= options.MaxBytes)
                        return new(encoded, $"{bitmap.PixelWidth}×{bitmap.PixelHeight} · WebP · {SizeLabel(encoded.Length)}");
                    continue;
                }
                using var output = new InMemoryRandomAccessStream();
                var codec = options.Format == "PNG" ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId;
                var properties = new BitmapPropertySet();
                if (options.Format != "PNG") properties.Add("ImageQuality", new BitmapTypedValue(quality / 100f, PropertyType.Single));
                var encoder = await BitmapEncoder.CreateAsync(codec, output, properties).AsTask(token);
                encoder.SetSoftwareBitmap(bitmap); encoder.IsThumbnailGenerated = false;
                await encoder.FlushAsync().AsTask(token);
                if (output.Size > (ulong)options.MaxBytes) continue;
                output.Seek(0);
                var bytes = new byte[checked((int)output.Size)];
                using var stream = output.AsStreamForRead(); await stream.ReadExactlyAsync(bytes, token);
                return new(bytes, $"{bitmap.PixelWidth}×{bitmap.PixelHeight} · {options.Format} · {SizeLabel(bytes.Length)}" + suffix);
            }
        }
        return null;
    }

    private static string SizeLabel(int bytes) => bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024} KB";

    private static async Task<SoftwareBitmap> ResizeWebPAsync(WebPPixels image, BitmapTransform transform, CancellationToken token)
    {
        var width = checked((int)transform.ScaledWidth); var height = checked((int)transform.ScaledHeight);
        var pixels = await Task.Run(() =>
        {
            var result = new byte[checked(width * height * 4)];
            for (var y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                var sy = Math.Clamp((y + .5) * image.Height / height - .5, 0, image.Height - 1);
                var y0 = (int)sy; var y1 = Math.Min(y0 + 1, image.Height - 1); var fy = sy - y0;
                for (var x = 0; x < width; x++)
                {
                    var sx = Math.Clamp((x + .5) * image.Width / width - .5, 0, image.Width - 1);
                    var x0 = (int)sx; var x1 = Math.Min(x0 + 1, image.Width - 1); var fx = sx - x0;
                    var target = (y * width + x) * 4;
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var top = image.Bgra[(y0 * image.Width + x0) * 4 + channel] * (1 - fx) + image.Bgra[(y0 * image.Width + x1) * 4 + channel] * fx;
                        var bottom = image.Bgra[(y1 * image.Width + x0) * 4 + channel] * (1 - fx) + image.Bgra[(y1 * image.Width + x1) * 4 + channel] * fx;
                        result[target + channel] = (byte)Math.Clamp(Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
                    }
                    result[target + 3] = 255;
                }
            }
            return result;
        }, token);
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
    }

    private static async Task<bool> HasNormalOrientationAsync(BitmapDecoder decoder, CancellationToken token)
    {
        if (decoder.OrientedPixelWidth != decoder.PixelWidth || decoder.OrientedPixelHeight != decoder.PixelHeight) return false;
        try
        {
            var properties = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation"]).AsTask(token);
            return !properties.TryGetValue("System.Photo.Orientation", out var property) || Convert.ToInt32(property.Value) == 1;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }
}
