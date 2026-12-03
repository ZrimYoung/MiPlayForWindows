using System.Runtime.InteropServices;
using System.Threading.Channels;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Platform.Mac;

/// <summary>Local output is a best-effort consumer; slow devices never block the shared tap or encoder.</summary>
public sealed class MacLocalPlayback : IDesktopLocalPlayback, IAsyncDisposable
{
    private readonly Channel<(PcmFrameRead Frame, int Generation)> queue = Channel.CreateBounded<(PcmFrameRead, int)>(
        new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Lock referenceGate = new();
    private readonly Task worker;
    private DesktopLocalOutput[] configured = [];
    private string status = "";
    private Reference? reference;
    private int generation;
    public string Status => Volatile.Read(ref status);

    public MacLocalPlayback() => worker = Task.Run(RenderAsync);

    public void Configure(IReadOnlyList<DesktopLocalOutput> devices)
    {
        Volatile.Write(ref configured, devices.ToArray());
        queue.Writer.TryWrite(default);
    }

    public void Write(PcmFrameRead frame, CaptureSelection selection)
    {
        if (selection is CaptureSelection.InputDevice { EndpointId: "BlackHole2ch_UID" or "BlackHole16ch_UID" } &&
            Volatile.Read(ref configured).Length > 0)
            queue.Writer.TryWrite((frame, Volatile.Read(ref generation)));
    }

    public void UpdateReference(ulong sourceMicroseconds, ulong presentationMicroseconds)
    {
        if (Volatile.Read(ref configured).Length == 0 || presentationMicroseconds < sourceMicroseconds ||
            presentationMicroseconds - sourceMicroseconds > 4_500_000) return;
        lock (referenceGate)
        {
            var time = PcmPresentationTimestamp.GetElapsedRealtimeNanoseconds() / 1000;
            var delay = (double)(presentationMicroseconds - sourceMicroseconds);
            if (reference is { } previous && time - previous.At < 350_000)
            {
                if (sourceMicroseconds <= previous.Source) return;
                if (Math.Abs(previous.Offset - delay) < 100_000)
                    delay = .9 * previous.Offset + .1 * delay;
            }
            Volatile.Write(ref reference, new(sourceMicroseconds, time, delay));
        }
    }

    public void EndCapture()
    {
        lock (referenceGate)
        {
            Interlocked.Increment(ref generation);
            Volatile.Write(ref reference, null);
        }
        queue.Writer.TryWrite(default);
    }

    private async Task RenderAsync()
    {
        var outputs = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        var attempts = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var outputGeneration = -1;
        long nativeClockOffsetUs = 0;
        try
        {
            await foreach (var (frame, capturedGeneration) in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var desired = Volatile.Read(ref configured);
                var current = Volatile.Read(ref generation);
                if (outputGeneration != current)
                {
                    foreach (var handle in outputs.Values) mp_local_stop(handle);
                    outputs.Clear();
                    attempts.Clear();
                    outputGeneration = current;
                    nativeClockOffsetUs = (long)(NativeAudio.mp_time_nanos() / 1000) -
                        (long)(PcmPresentationTimestamp.GetElapsedRealtimeNanoseconds() / 1000);
                }
                foreach (var id in outputs.Keys.Where(id => !desired.Any(device => device.DeviceId == id)).ToArray())
                    Close(id, outputs, attempts);

                if (frame.Bytes is null || capturedGeneration != current || desired.Length == 0)
                {
                    if (outputs.Count == 0) Volatile.Write(ref status, "");
                    continue;
                }

                var now = PcmPresentationTimestamp.GetElapsedRealtimeNanoseconds() / 1000;
                var clock = Volatile.Read(ref reference);
                if (clock is null || (long)now - (long)clock.At > 350_000)
                {
                    if (clock is null || now - clock.At > 2_000_000)
                        foreach (var id in outputs.Keys.ToArray()) Close(id, outputs, attempts);
                    Volatile.Write(ref status, "等待同步投放");
                    continue;
                }

                foreach (var device in desired)
                {
                    var id = device.DeviceId;
                    if (now >= attempts.GetValueOrDefault(id))
                    {
                        if (outputs.TryGetValue(id, out var open) && mp_local_alive(open) == 0)
                            Close(id, outputs, attempts);
                        if (!outputs.ContainsKey(id) && mp_local_start(id, out var handle) == 0)
                            outputs.Add(id, handle);
                        attempts[id] = now + 2_000_000;
                    }

                    if (!outputs.TryGetValue(id, out var target)) continue;
                    if (frame.CaptureDiscontinuity || frame.ReanchorPresentationTimeline) mp_local_clear(target);
                    mp_local_write(target, frame.Bytes, frame.Bytes.Length / 4,
                        (ulong)Math.Max(0, (long)frame.PresentationTimeMicroseconds + nativeClockOffsetUs),
                        clock.Offset, (ulong)Math.Max(0, (long)clock.At + nativeClockOffsetUs),
                        device.Volume, device.DelayMilliseconds);
                }
                Volatile.Write(ref status, outputs.Count == 0 ? "所选本机输出不可用" : $"本机输出 · {outputs.Count}/{desired.Length}");
            }
        }
        finally
        {
            foreach (var handle in outputs.Values) mp_local_stop(handle);
        }
    }

    private static void Close(string id, Dictionary<string, IntPtr> outputs, Dictionary<string, ulong> attempts)
    {
        if (outputs.Remove(id, out var handle)) mp_local_stop(handle);
        attempts.Remove(id);
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
    }

    private sealed record Reference(ulong Source, ulong At, double Offset);
    private const string Library = "MiPlayAudio";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mp_local_start([MarshalAs(UnmanagedType.LPUTF8Str)] string uid, out IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mp_local_stop(IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mp_local_alive(IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mp_local_clear(IntPtr handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mp_local_write(IntPtr handle, byte[] pcm, int frames, ulong captureUs,
        double offsetUs, ulong referenceUs, int volume, int delayMilliseconds);
}
