using System.Text.Json;

namespace MiPlay.Platform.Windows;

internal sealed record DefaultRouteSnapshot(Guid Id, string VirtualEndpointId,
    string? PreviousConsoleEndpointId, string? PreviousMultimediaEndpointId);

/// <summary>Keeps one route recovery record per Windows user, with a cross-process lock.</summary>
internal sealed class WindowsDefaultRouteRecoveryJournal(string directory)
{
    internal Record Open()
    {
        Directory.CreateDirectory(directory);
        return new Record(Path.Combine(directory, "default-route.json"));
    }

    internal sealed class Record(string path) : IDisposable
    {
        private readonly FileStream owner = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        internal DefaultRouteSnapshot? Read()
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            if (stream.Length > 32 * 1024) throw new IOException("上次投放的音频路由记录无效。");
            DefaultRouteSnapshot? snapshot;
            try { snapshot = JsonSerializer.Deserialize<DefaultRouteSnapshot>(stream); }
            catch (JsonException error) { throw new IOException("上次投放的音频路由记录无效。", error); }
            if (snapshot is null || snapshot.Id == Guid.Empty || string.IsNullOrWhiteSpace(snapshot.VirtualEndpointId))
                throw new IOException("上次投放的音频路由记录无效。");
            return snapshot;
        }

        internal void Write(DefaultRouteSnapshot snapshot)
        {
            if (snapshot.PreviousConsoleEndpointId is null && snapshot.PreviousMultimediaEndpointId is null)
            {
                Clear();
                return;
            }
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, snapshot);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }

        internal void Clear() => File.Delete(path);

        public void Dispose() => owner.Dispose();
    }
}
