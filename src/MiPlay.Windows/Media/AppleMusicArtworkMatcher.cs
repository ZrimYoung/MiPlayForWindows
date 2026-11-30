using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace MiPlay.Windows.Media;

/// <summary>Matches the current player's picture, rather than guessing a recording by title.</summary>
internal static class AppleMusicArtworkMatcher
{
    private const uint Edge = 64;
    private sealed record Sample(uint Width, uint Height, byte[] Pixels);

    public static Task<bool> IsSameCoverAsync(byte[] system, byte[] candidate, CancellationToken token) =>
        MatchAsync(system, candidate, false, token);
    public static Task<bool> IsHigherResolutionMatchAsync(byte[] system, byte[] candidate, CancellationToken token) =>
        MatchAsync(system, candidate, true, token);

    private static async Task<bool> MatchAsync(byte[] system, byte[] candidate, bool higher, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var expected = await ReadAsync(system, token);
            var actual = await ReadAsync(candidate, token);
            if (expected is null || actual is null) return false;
            if (higher && (actual.Width <= expected.Width || actual.Height <= expected.Height)) return false;
            var expectedAspect = expected.Width / (double)expected.Height;
            var actualAspect = actual.Width / (double)actual.Height;
            if (Math.Abs(expectedAspect / actualAspect - 1) > .01) return false;
            double absolute = 0, squares = 0, variance = 0;
            var means = new double[3];
            for (var i = 0; i < expected.Pixels.Length; i += 4)
                for (var channel = 0; channel < 3; channel++) means[channel] += expected.Pixels[i + channel];
            for (var channel = 0; channel < 3; channel++) means[channel] /= Edge * Edge;
            // Constrain each region as well as the global error: a different edition's
            // small title/banner must not be lost in a low overall average.
            for (var blockY = 0; blockY < 8; blockY++)
                for (var blockX = 0; blockX < 8; blockX++)
                {
                    double blockError = 0;
                    for (var y = blockY * 8; y < blockY * 8 + 8; y++)
                        for (var x = blockX * 8; x < blockX * 8 + 8; x++)
                            for (var channel = 0; channel < 3; channel++)
                            {
                                var i = (y * (int)Edge + x) * 4 + channel;
                                var error = expected.Pixels[i] - actual.Pixels[i];
                                absolute += Math.Abs(error); squares += error * error; blockError += error * error;
                                var deviation = expected.Pixels[i] - means[channel];
                                variance += deviation * deviation;
                            }
                    if (Math.Sqrt(blockError / (8 * 8 * 3)) > 14) return false;
                }
            const double count = Edge * Edge * 3;
            // Uniform placeholders carry too little information to establish identity.
            return variance / count >= 36 && absolute / count <= 4 && Math.Sqrt(squares / count) <= 7;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    private static async Task<Sample?> ReadAsync(byte[] source, CancellationToken token)
    {
        if (source.Length is 0 or > WindowsArtworkEncoder.MaximumSourceBytes) return null;
        // Use our private decoder even when Windows has no WebP extension.
        var webp = NativeWebP.IsWebP(source);
        int originalWidth = 0, originalHeight = 0;
        if (webp && !NativeWebP.TryGetDimensions(source, out originalWidth, out originalHeight)) return null;
        var bytes = webp
            ? await WindowsArtworkEncoder.CreateDisplayPreviewAsync(source, token) : source;
        if (bytes is null) return null;
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask(token); stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        if (decoder.FrameCount != 1 || decoder.PixelWidth < 32 || decoder.PixelHeight < 32 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) return null;
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = Edge, ScaledHeight = Edge, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
        return new(webp ? (uint)originalWidth : decoder.OrientedPixelWidth,
            webp ? (uint)originalHeight : decoder.OrientedPixelHeight, data.DetachPixelData());
    }
}
