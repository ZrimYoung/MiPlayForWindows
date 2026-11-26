using System.Security.Cryptography;
using System.Text;

namespace MiPlay.Platform.Windows;

/// <summary>Records only mute changes applied by MiPlay, with an OS lock while the lease is live.</summary>
internal sealed class EndpointMuteRecoveryJournal(string directory)
{
    public Record Open(string endpointId)
    {
        Directory.CreateDirectory(directory);
        return new Record(PathFor(endpointId), endpointId);
    }

    public string[] GetAbandonedEndpoints()
    {
        if (!Directory.Exists(directory)) return [];
        var endpoints = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.mute"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length > 4096) continue;
                using var reader = new StreamReader(stream);
                var endpointId = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(endpointId) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(PathFor(endpointId), path)) continue;
                using var record = Open(endpointId);
                if (record.Exists) endpoints.Add(endpointId);
            }
            catch (IOException) { } // Live lease, or another instance has just recovered it.
        }
        return [.. endpoints];
    }

    private string PathFor(string endpointId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(endpointId.ToUpperInvariant()));
        return Path.Combine(directory, Convert.ToHexString(hash) + ".mute");
    }

    internal sealed class Record(string path, string endpointId) : IDisposable
    {
        private readonly object gate = new();
        private readonly FileStream owner = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        private bool disposed;

        public bool Exists => File.Exists(path);

        public void Arm()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var temporary = path + ".tmp";
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(Encoding.UTF8.GetBytes(endpointId));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
        }

        public void Disarm()
        {
            lock (gate)
            {
                if (!disposed) File.Delete(path);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                owner.Dispose();
            }
        }
    }
}
