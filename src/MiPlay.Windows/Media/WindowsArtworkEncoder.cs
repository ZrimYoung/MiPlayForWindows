using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Graphics.Imaging;
using global::Windows.Foundation;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media;

internal sealed record PreparedArtwork(byte[] Bytes, string Summary);

/// <summary>Uses Windows' image codecs; bounds both source allocation and transmitted output.</summary>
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

    public static async Task<PreparedArtwork?> EncodeAsync(byte[] source, ArtworkOptions options, CancellationToken token)
    {
        if (source.Length is 0 or > MaximumSourceBytes) return null;
        using var input = new InMemoryRandomAccessStream();
        await input.WriteAsync(source.AsBuffer()).AsTask(token); input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) return null;
        var sameFormat = options.Format == "PNG" ? decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId
            : decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId;
        if (options.PreserveOriginal && sameFormat && decoder.FrameCount == 1 && source.Length <= options.MaxBytes &&
            Math.Max(decoder.PixelWidth, decoder.PixelHeight) <= options.MaxDimension && await HasNormalOrientationAsync(decoder, token))
            return new(source, $"{decoder.PixelWidth}×{decoder.PixelHeight} · {options.Format} · {source.Length / 1024} KB · 原图直传");

        var maximum = (int)Math.Min(Math.Max(decoder.PixelWidth, decoder.PixelHeight), (uint)options.MaxDimension);
        var edges = new[] { maximum, 1024, 768, 512, 384, 256, 128, 64 }.Where(n => n <= maximum).Distinct();
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            var ratio = Math.Min(1, edge / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform { ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * ratio)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * ratio)), InterpolationMode = BitmapInterpolationMode.Fant };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
            var qualities = options.Format == "PNG" ? new[] { options.Quality } : new[] { options.Quality, 80, 65, 50, 35 }.Where(n => n <= options.Quality).Distinct();
            foreach (var quality in qualities)
            {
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
                return new(bytes, $"{bitmap.PixelWidth}×{bitmap.PixelHeight} · {options.Format} · {bytes.Length / 1024} KB");
            }
        }
        return null;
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
