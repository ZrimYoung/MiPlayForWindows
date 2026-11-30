using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MiPlay.Windows.Media;

internal sealed record WebPPixels(int Width, int Height, byte[] Bgra, int Orientation);

/// <summary>Loads only the bundled x64 codec. Native output always belongs to WebPFree.</summary>
internal static class NativeWebP
{
    private const long MaximumPixels = 64_000_000;
    private static readonly Lazy<Exports?> Codec = new(Load);
    public static bool IsAvailable => Codec.Value is not null;
    public static bool IsWebP(ReadOnlySpan<byte> bytes) => bytes.Length >= 12 &&
        bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8);

    private static Exports? Load()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
        var handle = nint.Zero;
        try
        {
            if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, "libMiPlayWebP.dll"), out handle)) return null;
            return new(handle);
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or ArgumentException)
        { if (handle != 0) NativeLibrary.Free(handle); return null; }
    }

    internal static WebPPixels? Decode(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > WindowsArtworkEncoder.MaximumSourceBytes || !TryContainer(bytes, out var orientation) || orientation != 1) return null;
        var codec = Codec.Value;
        if (codec is null || codec.Info(bytes, (nuint)bytes.Length, out var width, out var height) == 0 ||
            width <= 0 || height <= 0 || (long)width * height > MaximumPixels) return null;
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        if (codec.Decode(bytes, (nuint)bytes.Length, pixels, (nuint)pixels.Length, stride) == 0) return null;
        token.ThrowIfCancellationRequested();
        return new(width, height, pixels, orientation);
    }

    internal static bool TryGetDimensions(byte[] bytes, out int width, out int height)
    {
        width = height = 0;
        return bytes.Length is > 0 and <= WindowsArtworkEncoder.MaximumSourceBytes &&
            TryContainer(bytes, out var orientation) && orientation == 1 && Codec.Value is { } codec &&
            codec.Info(bytes, (nuint)bytes.Length, out width, out height) != 0 &&
            width > 0 && height > 0 && (long)width * height <= MaximumPixels;
    }

    internal static byte[]? Encode(byte[] pixels, int width, int height, int quality, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (width <= 0 || height <= 0 || width > 2048 || height > 2048 || pixels.Length != checked(width * height * 4)) return null;
        var codec = Codec.Value;
        if (codec is null) return null;
        nint output = 0;
        try
        {
            var length = codec.Encode(pixels, width, height, checked(width * 4), Math.Clamp(quality, 1, 100), out output);
            token.ThrowIfCancellationRequested();
            if (output == 0 || length == 0 || length > WindowsArtworkEncoder.MaximumSourceBytes) return null;
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(output, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { if (output != 0) codec.Free(output); }
    }

    // libwebp's basic decoder is intentionally used for static images only.
    // Validate RIFF lengths before native allocation and never pass animations through.
    private static bool TryContainer(ReadOnlySpan<byte> bytes, out int orientation)
    {
        orientation = 1;
        if (!IsWebP(bytes) || BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4)) != bytes.Length - 8) return false;
        var images = 0;
        var hasExif = false;
        var hasExtendedHeader = false;
        for (var offset = 12; offset < bytes.Length;)
        {
            if (bytes.Length - offset < 8) return false;
            var tag = bytes.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            var end = (long)offset + 8 + length;
            var next = end + (length & 1);
            if (next > bytes.Length) return false;
            var data = bytes.Slice(offset + 8, checked((int)length));
            if (tag.SequenceEqual("ANIM"u8) || tag.SequenceEqual("ANMF"u8)) return false;
            if (tag.SequenceEqual("VP8X"u8))
            {
                if (hasExtendedHeader || offset != 12 || data.Length != 10 || (data[0] & 2) != 0) return false;
                hasExtendedHeader = true;
            }
            if (tag.SequenceEqual("VP8 "u8) || tag.SequenceEqual("VP8L"u8)) images++;
            if (tag.SequenceEqual("EXIF"u8))
            {
                if (hasExif || !TryOrientation(data, out orientation)) return false;
                hasExif = true;
            }
            offset = checked((int)next);
        }
        return images == 1;
    }

    private static bool TryOrientation(ReadOnlySpan<byte> data, out int orientation)
    {
        orientation = 1;
        if (data.StartsWith("Exif\0\0"u8)) data = data[6..];
        if (data.Length < 8) return false;
        var little = data[..2].SequenceEqual("II"u8);
        if (!little && !data[..2].SequenceEqual("MM"u8)) return false;
        if (U16(data[2..], little) != 42) return false;
        var offset = U32(data[4..], little);
        if (offset > data.Length - 2) return false;
        var directory = data[(int)offset..];
        var count = U16(directory, little);
        if ((long)count * 12 + 2 > directory.Length) return false;
        for (var i = 0; i < count; i++)
        {
            var entry = directory.Slice(2 + i * 12, 12);
            if (U16(entry, little) != 0x112) continue;
            if (U16(entry[2..], little) != 3 || U32(entry[4..], little) != 1) return false;
            orientation = U16(entry[8..], little);
            return orientation is >= 1 and <= 8;
        }
        return true;
    }
    private static ushort U16(ReadOnlySpan<byte> value, bool little) => little
        ? BinaryPrimitives.ReadUInt16LittleEndian(value) : BinaryPrimitives.ReadUInt16BigEndian(value);
    private static uint U32(ReadOnlySpan<byte> value, bool little) => little
        ? BinaryPrimitives.ReadUInt32LittleEndian(value) : BinaryPrimitives.ReadUInt32BigEndian(value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetInfo([In] byte[] data, nuint length, out int width, out int height);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint DecodeInto([In] byte[] data, nuint length, [Out] byte[] output, nuint outputSize, int stride);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint EncodeBgra([In] byte[] pixels, int width, int height, int stride, float quality, out nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeOutput(nint output);
    private sealed class Exports
    {
        // Retain the module for the process lifetime; delegates may execute concurrently.
        internal readonly nint Handle;
        internal readonly GetInfo Info;
        internal readonly DecodeInto Decode;
        internal readonly EncodeBgra Encode;
        internal readonly FreeOutput Free;
        internal Exports(nint handle)
        {
            Handle = handle;
            Info = Export<GetInfo>(handle, "WebPGetInfo");
            Decode = Export<DecodeInto>(handle, "WebPDecodeBGRAInto");
            Encode = Export<EncodeBgra>(handle, "WebPEncodeBGRA");
            Free = Export<FreeOutput>(handle, "WebPFree");
        }
        private static T Export<T>(nint handle, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
    }
}
