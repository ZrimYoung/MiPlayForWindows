using System.Security.Cryptography;

namespace MiPlay.Windows.Media.Lyrics;

internal sealed record QqNativeIdentityLayoutKey(int ProcessId, long ProcessStartUtcTicks, string Path,
    long Length, long ModifiedTicks, string Version);
internal sealed record QqNativeIdentityCachedLayout(QqNativeIdentityLayoutKey Key,
    QqNativeIdentityLayout? Layout, string Sha256);

// Used only under QqNativeIdentityReader's semaphore. An unsupported result is
// deliberately a cache entry too; process birth and file revision invalidate it.
internal sealed class QqNativeIdentityLayoutCache
{
    private QqNativeIdentityCachedLayout? current;

    internal QqNativeIdentityCachedLayout Get(QqNativeIdentityLayoutKey key, Func<byte[]> load)
    {
        if (current?.Key == key) return current;
        current = null;
        var bytes = load();
        if (key.Length != bytes.LongLength || bytes.Length > QqNativeIdentityLayout.MaximumImageBytes)
            throw new InvalidDataException();
        _ = QqNativeIdentityLayout.TryParse(bytes, out var layout);
        current = new(key, layout, Convert.ToHexString(SHA256.HashData(bytes)));
        return current;
    }

    internal void Clear() => current = null;
}
