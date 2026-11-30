using System.Security.Cryptography;

namespace MiPlay.Windows.Media;

internal sealed record AppleMusicArtworkRequest(MediaTrack Track, byte[]? SystemArtwork, string BindingKey);
internal sealed record AppleMusicArtworkResult(byte[] Bytes, string Origin);
internal interface IAppleMusicArtworkResolver
{
    Task<AppleMusicArtworkResult?> ResolveAsync(AppleMusicArtworkRequest request, CancellationToken token);
}
internal sealed record EnhancementSnapshot(byte[]? Bytes, string Status);

/// <summary>One resolver at a time, with only the latest pending request and current image retained.</summary>
internal sealed class AppleMusicArtworkEnhancer(IAppleMusicArtworkResolver resolver, Action changed,
    Func<DateTimeOffset>? utcNow = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Func<DateTimeOffset> now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private AppleMusicArtworkRequest? desired;
    private RequestKey? key;
    private EnhancementSnapshot snapshot = new(null, "等待 Apple Music 曲目信息");
    private CancellationTokenSource? active;
    private Task? worker;
    private bool running, pending, disposed;
    private long generation;
    private DateTimeOffset retryAfter;

    public static bool IsAppleMusicSource(string sourceId) =>
        string.Equals(sourceId, "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(sourceId, "AppleMusic.exe", StringComparison.OrdinalIgnoreCase);

    public EnhancementSnapshot Request(AppleMusicArtworkRequest request, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(request);
        CancellationTokenSource? cancel = null;
        EnhancementSnapshot result;
        lock (gate)
        {
            if (disposed) return new(null, "高清封面服务已关闭");
            if (!enabled || !IsAppleMusicSource(request.Track.SourceId) || string.IsNullOrWhiteSpace(request.Track.Title) ||
                request.SystemArtwork?.Length > WindowsArtworkEncoder.MaximumSourceBytes)
            {
                cancel = ClearLocked(!enabled ? "已关闭 Apple Music 高清封面" : "当前来源不支持 Apple Music 高清封面");
            }
            else
            {
                var next = new RequestKey(request.Track, request.BindingKey,
                    request.SystemArtwork is null ? "" : Convert.ToHexString(SHA256.HashData(request.SystemArtwork)));
                if (next != key)
                {
                    generation++; key = next; desired = request; pending = true;
                    retryAfter = DateTimeOffset.MinValue;
                    snapshot = new(null, "正在查找 Apple Music 高清封面…");
                    cancel = active;
                }
                else if (snapshot.Bytes is null && active is null && !pending && now() >= retryAfter)
                {
                    desired = request; pending = true;
                    snapshot = new(null, "正在重试 Apple Music 高清封面…");
                }
                if (pending && !running) { running = true; worker = Task.Run(PumpAsync); }
            }
            result = snapshot;
        }
        Cancel(cancel);
        return result;
    }

    public void Reset()
    {
        CancellationTokenSource? cancel;
        lock (gate) { if (disposed) return; cancel = ClearLocked("等待 Apple Music 曲目信息"); }
        Cancel(cancel);
    }

    private CancellationTokenSource? ClearLocked(string status)
    {
        generation++; key = null; desired = null; pending = false;
        retryAfter = DateTimeOffset.MinValue; snapshot = new(null, status);
        return active;
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            AppleMusicArtworkRequest request;
            RequestKey? requestKey;
            long revision;
            CancellationTokenSource cancellation;
            lock (gate)
            {
                if (disposed || !pending || desired is null) { running = false; return; }
                request = desired; requestKey = key; revision = generation;
                pending = false; active = cancellation = new();
            }
            AppleMusicArtworkResult? result = null;
            try { result = await resolver.ResolveAsync(request, cancellation.Token).ConfigureAwait(false); }
            catch (Exception) { /* An unavailable enhancement never interrupts system artwork. */ }
            var notify = false;
            lock (gate)
            {
                active = null;
                if (!disposed && !cancellation.IsCancellationRequested && generation == revision && requestKey == key)
                {
                    if (result is { Bytes.Length: > 0 and <= WindowsArtworkEncoder.MaximumSourceBytes })
                    {
                        var origin = result.Origin ?? "Apple Music 高清封面";
                        snapshot = new(result.Bytes, origin[..Math.Min(origin.Length, 256)]);
                        notify = true;
                    }
                    else
                    {
                        snapshot = new(null, "未找到可确认的高清封面，保留系统封面；稍后重试");
                        retryAfter = now().AddSeconds(30);
                    }
                }
            }
            cancellation.Dispose();
            if (notify)
            {
                lock (gate) notify = !disposed && generation == revision && requestKey == key;
                if (notify) try { changed(); } catch (Exception) { }
            }
        }
    }

    private static void Cancel(CancellationTokenSource? cancellation)
    { try { cancellation?.Cancel(); } catch (Exception e) when (e is ObjectDisposedException or AggregateException) { } }

    public async ValueTask DisposeAsync()
    {
        Task? completion;
        CancellationTokenSource? cancel;
        lock (gate)
        {
            if (disposed) return;
            disposed = true; cancel = ClearLocked("高清封面服务已关闭"); completion = worker;
        }
        Cancel(cancel);
        if (completion is not null)
            try { await completion.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { /* A resolver ignoring cancellation cannot delay application shutdown. */ }
    }

    private sealed record RequestKey(MediaTrack Track, string BindingKey, string ThumbnailHash);
}
