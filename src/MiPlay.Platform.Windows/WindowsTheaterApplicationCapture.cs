using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Core.Audio;

namespace MiPlay.Platform.Windows;

public static class WindowsTheaterApplicationCapture
{
    public static IAsyncEnumerable<TheaterAudioBlock> ReadAsync(
        IAudioSourceCatalog platform, AudioSourceItem application, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        CancellationToken token = default)
    {
        if (application.ProcessId is not { } pid) throw new ArgumentException("请选择音频应用。", nameof(application));
        var process = new CaptureSelection.Process(pid, application.DisplayName)
            { StartedAt = application.ProcessStartedAt };
        return ReadAsync(platform, process, strength, mode, notify, token);
    }

    /// <summary>Adapts the ordinary system/application capture to the shared PCM processing bus.</summary>
    public static async IAsyncEnumerable<TheaterAudioBlock> ReadAsync(
        IAudioSourceCatalog platform, CaptureSelection selection, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac, 160);
        await using var capture = platform.CreateCapture(selection);
        Exception? failure = null;
        void Failed(object? sender, Exception error)
        {
            Interlocked.Exchange(ref failure, error);
            buffer.Complete();
        }
        capture.CaptureFailed += Failed;
        try
        {
            await capture.StartAsync(buffer, token).ConfigureAwait(false);
            var surround = new TheaterSurroundProcessor(strength, mode);
            TheaterChannel[] stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];
            var peaks = new float[2];
            var busPeaks = new float[8];
            long sample = 0, discontinuities = 0, overruns = 0;
            double maximumProcessing = 0;
            var meter = Stopwatch.StartNew();
            while (true)
            {
                PcmFrameRead frame;
                try { frame = await buffer.ReadCapturedFrameAsync(token).ConfigureAwait(false); }
                catch (EndOfStreamException) when (Volatile.Read(ref failure) is { } cause)
                { throw new IOException("应用音频采集中断。", cause); }
                var started = Stopwatch.GetTimestamp();
                var pcm = new float[frame.Bytes.Length / sizeof(short)];
                var samples = MemoryMarshal.Cast<byte, short>(frame.Bytes);
                for (var i = 0; i < samples.Length; i++)
                {
                    pcm[i] = samples[i] / 32768f;
                    peaks[i % 2] = Math.Max(peaks[i % 2], Math.Abs(pcm[i]));
                }
                var dropped = buffer.Overruns;
                var gap = frame.CaptureDiscontinuity || dropped != overruns;
                if (gap) discontinuities++;
                overruns = dropped;
                var block = surround.Process(new(sample, stereo, pcm, gap));
                sample += block.FrameCount;
                for (var i = 0; i < block.InterleavedSamples.Length; i++)
                    busPeaks[i % 8] = Math.Max(busPeaks[i % 8], Math.Abs(block.InterleavedSamples[i]));
                maximumProcessing = Math.Max(maximumProcessing, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (meter.ElapsedMilliseconds >= 200)
                {
                    notify(new(48000, 16, 3, stereo, peaks.ToArray(), discontinuities, 0, maximumProcessing)
                        { BusPeaks = busPeaks.ToArray() });
                    Array.Clear(peaks);
                    Array.Clear(busPeaks);
                    meter.Restart();
                }
                yield return block;
            }
        }
        finally { capture.CaptureFailed -= Failed; }
    }
}
