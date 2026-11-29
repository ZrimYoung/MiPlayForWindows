using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using MiPlay.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace MiPlay.Platform.Windows;

public sealed record TheaterCaptureEndpoint(string Id, string Name);
public enum TheaterCaptureMode { EndpointFormat, Exclusive51, Exclusive51Side, Exclusive71 }
public sealed record TheaterCaptureReading(
    int SampleRate, int BitDepth, uint ChannelMask, IReadOnlyList<TheaterChannel> Channels,
    IReadOnlyList<float> Peaks, long Discontinuities, long ClippedSamples, double MaximumProcessingMilliseconds)
{
    // Peaks on the canonical 7.1 bus, after the selected surround processing and before speaker routing.
    public IReadOnlyList<float> BusPeaks { get; init; } = [];
}

/// <summary>Reads a selected WASAPI recording endpoint without changing Windows audio routing.</summary>
public static class WindowsTheaterCapture
{
    public static IReadOnlyList<TheaterCaptureEndpoint> GetEndpoints()
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<TheaterCaptureEndpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device) result.Add(new(device.ID, device.FriendlyName));
        }
        return result.OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async IAsyncEnumerable<TheaterAudioBlock> ReadAsync(
        string endpointId, float surroundStrength, Action<TheaterCaptureReading>? onReading = null,
        TheaterCaptureMode mode = TheaterCaptureMode.EndpointFormat,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        TheaterSurroundMode surroundMode = TheaterSurroundMode.All)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queue = Channel.CreateBounded<TheaterAudioBlock>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var worker = Task.Run(() =>
        {
            try
            {
                CaptureWithRecovery(endpointId, surroundStrength, mode, surroundMode, queue.Writer, onReading, stop.Token);
                queue.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                queue.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(ex);
            }
        });
        try
        {
            await foreach (var block in queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return block;
        }
        finally
        {
            stop.Cancel();
            await worker.ConfigureAwait(false);
        }
    }

    private static void CaptureWithRecovery(string endpointId, float strength, TheaterCaptureMode mode, TheaterSurroundMode surroundMode,
        ChannelWriter<TheaterAudioBlock> output, Action<TheaterCaptureReading>? reading, CancellationToken token)
    {
        var progress = new CaptureProgress();
        for (var retry = 0; ; retry++)
        {
            var before = progress.NextSample;
            try
            {
                Capture(endpointId, strength, mode, surroundMode, output, reading, progress, token);
                return;
            }
            catch (COMException ex) when ((uint)ex.HResult is 0x88890004 or 0x88890010 or 0x88890026)
            {
                if (progress.NextSample - before > TheaterAudioBlock.SampleRate) retry = 0;
                if (retry >= 4) throw;
                progress.Discontinuities++;
                progress.PendingDiscontinuity = true;
                if (progress.OutputChannels is { } channels)
                {
                    const int frames = TheaterAudioBlock.SampleRate / 10;
                    var gap = new TheaterAudioBlock(progress.NextSample, channels, new float[frames * channels.Count], true);
                    if (output.TryWrite(gap)) progress.NextSample += frames;
                }
                if (token.WaitHandle.WaitOne(100)) return;
            }
        }
    }

    private static void Capture(string endpointId, float strength, TheaterCaptureMode mode, TheaterSurroundMode surroundMode,
        ChannelWriter<TheaterAudioBlock> output, Action<TheaterCaptureReading>? onReading, CaptureProgress progress, CancellationToken token)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        if (device.DataFlow != DataFlow.Capture || device.State != DeviceState.Active)
            throw new InvalidOperationException("所选录音端点不可用。");
        using var ready = new AutoResetEvent(false);
        var requested = mode switch
        {
            TheaterCaptureMode.Exclusive51 => new WaveFormatExtensible(48_000, 16, 6, 0x3F),
            TheaterCaptureMode.Exclusive51Side => new WaveFormatExtensible(48_000, 16, 6, 0x60F),
            TheaterCaptureMode.Exclusive71 => new WaveFormatExtensible(48_000, 16, 8, 0x63F),
            _ => null
        };
        using var client = OpenClient(device, requested, out var format);
        var decoder = new TheaterPcmDecoder(format);
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        var capture = client.AudioCaptureClient;
        var wake = new[] { ready, token.WaitHandle };
        var surround = new TheaterSurroundProcessor(strength, surroundMode);
        var peaks = new float[decoder.Channels.Count];
        var busPeaks = new float[TheaterAudioBlock.Surround71Layout.Count];
        var meter = Stopwatch.StartNew();
        long clippedSamples = 0;
        double maximumProcessing = 0;
        client.Start();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var signal = WaitHandle.WaitAny(wake, 500);
                if (signal == 1) break;
                var exclusivePacket = requested is not null && signal == 0;
                while (!token.IsCancellationRequested && (requested is null ? capture.GetNextPacketSize() > 0 : exclusivePacket))
                {
                    exclusivePacket = false;
                    var samples = capture.GetBuffer(out var frames, out var flags);
                    float[] pcm;
                    try
                    {
                        pcm = decoder.Decode(samples, frames, (flags & AudioClientBufferFlags.Silent) != 0);
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                    var started = Stopwatch.GetTimestamp();
                    if (frames == 0) break;
                    if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 && progress.NextSample > 0)
                    {
                        decoder.Reset();
                        progress.Discontinuities++;
                        progress.PendingDiscontinuity = true;
                    }
                    for (var channel = 0; channel < peaks.Length; channel++)
                    {
                        for (var sample = channel; sample < pcm.Length; sample += peaks.Length)
                        {
                            var magnitude = Math.Abs(pcm[sample]);
                            peaks[channel] = Math.Max(peaks[channel], magnitude);
                            if (magnitude > 1) clippedSamples++;
                        }
                    }
                    var normalized = decoder.Normalize(pcm);
                    if (normalized.Length > 0)
                    {
                        var block = surround.Process(new(progress.NextSample, decoder.Channels, normalized, progress.PendingDiscontinuity));
                        progress.OutputChannels = block.Channels;
                        if (onReading is not null)
                        {
                            for (var ch = 0; ch < busPeaks.Length; ch++)
                                for (var i = ch; i < block.InterleavedSamples.Length; i += busPeaks.Length)
                                    busPeaks[ch] = Math.Max(busPeaks[ch], Math.Abs(block.InterleavedSamples[i]));
                        }
                        progress.PendingDiscontinuity = !output.TryWrite(block);
                        if (progress.PendingDiscontinuity) progress.Discontinuities++;
                        else progress.NextSample += block.FrameCount;
                    }
                    maximumProcessing = Math.Max(maximumProcessing, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    if (onReading is not null && meter.ElapsedMilliseconds >= 200)
                    {
                        onReading(new(format.SampleRate, format.BitsPerSample, decoder.Mask, decoder.Channels,
                            peaks.ToArray(), progress.Discontinuities, clippedSamples, maximumProcessing)
                            { BusPeaks = busPeaks.ToArray() });
                        Array.Clear(peaks);
                        Array.Clear(busPeaks);
                        meter.Restart();
                    }
                }
            }
        }
        finally
        {
            try { client.Stop(); }
            catch (COMException) { }
        }
    }

    private static AudioClient OpenClient(MMDevice device, WaveFormat? requested, out WaveFormat format)
    {
        var client = device.AudioClient;
        try
        {
            format = requested ?? client.MixFormat;
            if (requested is null)
            {
                client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback,
                    0, 0, format, Guid.Empty);
            }
            else
            {
                if (!client.IsFormatSupported(AudioClientShareMode.Exclusive, format))
                    throw new NotSupportedException("这个录音端不支持所选的独占 PCM 格式。");
                try { InitializeExclusive(client, format, client.DefaultDevicePeriod); }
                catch (COMException ex) when ((uint)ex.HResult == 0x88890019)
                {
                    var period = (long)Math.Round(client.BufferSize * 10_000_000d / format.SampleRate);
                    client.Dispose();
                    client = device.AudioClient;
                    InitializeExclusive(client, format, period);
                }
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static void InitializeExclusive(AudioClient client, WaveFormat format, long period) =>
        client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, format, Guid.Empty);

    private sealed class CaptureProgress
    {
        internal long NextSample;
        internal bool PendingDiscontinuity;
        internal long Discontinuities;
        internal IReadOnlyList<TheaterChannel>? OutputChannels;
    }
}

internal sealed class TheaterPcmDecoder
{
    private static readonly (uint Mask, TheaterChannel Channel)[] WindowsLayout =
    [
        (0x001, TheaterChannel.FrontLeft), (0x002, TheaterChannel.FrontRight),
        (0x004, TheaterChannel.FrontCenter), (0x008, TheaterChannel.LowFrequency),
        (0x010, TheaterChannel.BackLeft), (0x020, TheaterChannel.BackRight),
        (0x100, TheaterChannel.BackCenter), (0x200, TheaterChannel.SideLeft), (0x400, TheaterChannel.SideRight)
    ];
    private readonly WaveFormat format;
    private readonly bool floatSamples;
    private readonly WdlResampler? resampler;
    private byte[] bytes = [];
    public IReadOnlyList<TheaterChannel> Channels { get; }
    public uint Mask { get; }

    internal TheaterPcmDecoder(WaveFormat format)
    {
        this.format = format;
        if (format.Channels is < 1 or > 8 || format.SampleRate is < 8_000 or > 384_000)
            throw new NotSupportedException("家庭影院支持最多八个 PCM 声道。");
        var standard = format;
        if (format is WaveFormatExtensible extensible)
        {
            var ptr = WaveFormat.MarshalToPtr(format);
            try { Mask = unchecked((uint)Marshal.ReadInt32(ptr, 20)); }
            finally { Marshal.FreeHGlobal(ptr); }
            standard = extensible.ToStandardWaveFormat();
        }
        if (Mask == 0 && format.Channels <= 2) Mask = format.Channels == 2 ? 3u : 4u;
        Channels = Array.AsReadOnly(WindowsLayout.Where(pair => (Mask & pair.Mask) != 0)
            .Select(pair => pair.Channel).ToArray());
        if (BitOperations.PopCount(Mask) != format.Channels || Channels.Count != format.Channels)
            throw new NotSupportedException($"录音端的声道布局不可识别（0x{Mask:X}）。");
        floatSamples = standard.Encoding == WaveFormatEncoding.IeeeFloat;
        if (!(floatSamples && format.BitsPerSample == 32) &&
            !(standard.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 16 or 24 or 32))
            throw new NotSupportedException("录音端必须提供未压缩的 PCM。");
        if (format.BlockAlign != format.Channels * format.BitsPerSample / 8)
            throw new NotSupportedException("录音端的 PCM 数据对齐方式不受支持。");
        if (format.SampleRate != TheaterAudioBlock.SampleRate)
        {
            resampler = new();
            resampler.SetMode(true, 0, true, 64, 32);
            resampler.SetFeedMode(true);
            resampler.SetRates(format.SampleRate, TheaterAudioBlock.SampleRate);
        }
    }

    internal void Reset() => resampler?.Reset();

    internal float[] Decode(nint data, int frames, bool silent)
    {
        var result = new float[checked(frames * Channels.Count)];
        if (silent || frames == 0) return result;
        var length = checked(frames * format.BlockAlign);
        if (bytes.Length < length) bytes = new byte[length];
        Marshal.Copy(data, bytes, 0, length);
        var step = format.BitsPerSample / 8;
        for (var i = 0; i < result.Length; i++)
        {
            var sample = bytes.AsSpan(i * step, step);
            var value = step switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
                _ when floatSamples => BinaryPrimitives.ReadSingleLittleEndian(sample),
                _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f
            };
            result[i] = float.IsFinite(value) ? value : 0;
        }
        return result;
    }

    internal float[] Normalize(float[] input)
    {
        if (resampler is null) return input;
        var channels = Channels.Count;
        var frames = input.Length / channels;
        var prepared = resampler.ResamplePrepare(frames, channels, out var buffer, out var offset);
        if (prepared != frames) throw new InvalidOperationException("多声道重采样无法接收采集帧。");
        input.CopyTo(buffer, offset);
        var capacity = checked((int)Math.Ceiling((double)frames * TheaterAudioBlock.SampleRate / format.SampleRate) + 64);
        var result = new float[checked(capacity * channels)];
        var produced = resampler.ResampleOut(result, 0, frames, capacity, channels);
        Array.Resize(ref result, produced * channels);
        return result;
    }
}
