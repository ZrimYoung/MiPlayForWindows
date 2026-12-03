using System.Buffers.Binary;
using System.Text;

namespace MiPlay.Windows.Media.Lyrics;

internal sealed record QqNativeIdentitySnapshot(uint SongId, string Title, string Artist, string Album,
    uint DurationMilliseconds, uint ProgressMilliseconds, uint PlaybackState)
{
    internal const int MaximumTextBytes = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal bool Matches(QqLyricsTrack track) => track.IsQq &&
        Same(Title, track.Title) && Same(Artist, track.Artist, artist: true) && Same(Album, track.Album) &&
        double.IsFinite(track.DurationSeconds) && track.DurationSeconds is > 0 and <= 86400 &&
        (DurationMilliseconds == 0 || Math.Abs(DurationMilliseconds / 1000.0 - track.DurationSeconds) <= 1.05);

    // The delegate is intentionally bounded to a single known address/length. No
    // enumeration of remote strings or searching of process-private pages occurs.
    internal static bool TryReadStable(Func<ulong, int, byte[]?> read, ulong address,
        out QqNativeIdentitySnapshot? snapshot, Action<uint, uint, uint, uint>? observeHeader = null)
    {
        snapshot = null;
        if (!TryRead(read, address, out var first, observeHeader) || !TryRead(read, address, out var second, observeHeader) ||
            first is null || second is null || first.SongId != second.SongId || first.Title != second.Title ||
            first.Artist != second.Artist || first.Album != second.Album ||
            first.DurationMilliseconds != second.DurationMilliseconds) return false;
        snapshot = second;
        return true;
    }

    private static bool TryRead(Func<ulong, int, byte[]?> read, ulong address,
        out QqNativeIdentitySnapshot? snapshot, Action<uint, uint, uint, uint>? observeHeader)
    {
        snapshot = null;
        if (!ValidAddress(address, QqNativeIdentityLayout.StructureBytes)) return false;
        var first = read(address, QqNativeIdentityLayout.StructureBytes);
        if (first?.Length != QqNativeIdentityLayout.StructureBytes) return false;
        var id = U32(first, 0x60);
        var duration = U32(first, 0x68);
        var progress = U32(first, 0x6C);
        var state = U32(first, 0x70);
        observeHeader?.Invoke(id, duration, progress, state);
        if (id == 0 || duration > 86400000) return false;
        if (!TryString(first.AsSpan(0, 24), read, out var title) ||
            !TryString(first.AsSpan(24, 24), read, out var artist) ||
            !TryString(first.AsSpan(48, 24), read, out var album)) return false;
        var last = read(address, QqNativeIdentityLayout.StructureBytes);
        if (last?.Length != QqNativeIdentityLayout.StructureBytes ||
            !first.AsSpan(0, 72).SequenceEqual(last.AsSpan(0, 72)) || U32(last, 0x60) != id ||
            U32(last, 0x68) != duration) return false;
        // Seek, pause and ending-state transitions are not changes of song
        // identity. QQ 22.71 also reports state=2/duration=0 after playback ends.
        // Duration=0 is retained as UNKNOWN, never filled from SMTC. The resolver
        // must independently verify positive duration through the exact-ID API.
        snapshot = new(id, title, artist, album, duration, U32(last, 0x6C), state);
        return true;
    }

    private static bool TryString(ReadOnlySpan<byte> descriptor, Func<ulong, int, byte[]?> read, out string value)
    {
        value = "";
        var length = U32(descriptor, 16);
        var capacity = U32(descriptor, 20);
        if (length is 0 or > MaximumTextBytes || capacity < length || capacity > 65535) return false;
        byte[] bytes;
        if (capacity == 15 && length <= 15) bytes = descriptor[..((int)length + 1)].ToArray();
        else
        {
            if (capacity < 16) return false;
            var pointer = U32(descriptor, 0);
            if (!ValidAddress(pointer, (int)length + 1)) return false;
            var remote = read(pointer, (int)length + 1);
            if (remote?.Length != length + 1) return false;
            bytes = remote;
        }
        if (bytes[^1] != 0 || bytes.AsSpan(0, (int)length).Contains((byte)0)) return false;
        try { value = StrictUtf8.GetString(bytes, 0, (int)length); }
        catch (DecoderFallbackException) { return false; }
        return !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }

    private static bool Same(string left, string right, bool artist = false)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        static string Normalize(string text) => string.Join(' ', text.Normalize(NormalizationForm.FormC)
            .Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var a = Normalize(left); var b = Normalize(right);
        if (artist)
        {
            a = string.Join('/', a.Split('/').Select(part => part.Trim()));
            b = string.Join('/', b.Split('/').Select(part => part.Trim()));
        }
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidAddress(ulong address, int count) => address >= 0x10000 && count > 0 &&
        count <= MaximumTextBytes + 1 && address + (ulong)count <= (ulong)uint.MaxValue + 1;
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
}
