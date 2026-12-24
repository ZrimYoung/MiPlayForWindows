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

    public static IAsyncEnumerable<TheaterAudioBlock> ReadProcessedAsync(
        IAudioSourceCatalog platform, AudioSourceItem application, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        Func<TheaterAudioBlock, TheaterAudioBlock> preprocess, CancellationToken token = default,
        TheaterPlaybackScene? scene = null)
    {
        if (application.ProcessId is not { } pid) throw new ArgumentException("请选择音频应用。", nameof(application));
        var process = new CaptureSelection.Process(pid, application.DisplayName)
            { StartedAt = application.ProcessStartedAt };
        return ReadProcessedAsync(platform, process, strength, mode, notify, preprocess, token, scene);
    }

    /// <summary>Adapts the ordinary system/application capture to the shared PCM processing bus.</summary>
    public static IAsyncEnumerable<TheaterAudioBlock> ReadAsync(
        IAudioSourceCatalog platform, CaptureSelection selection, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        CancellationToken token = default) => ReadCoreAsync(platform, selection, strength, mode, notify, null, token);

    public static IAsyncEnumerable<TheaterAudioBlock> ReadProcessedAsync(
        IAudioSourceCatalog platform, CaptureSelection selection, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        Func<TheaterAudioBlock, TheaterAudioBlock> preprocess, CancellationToken token = default,
        TheaterPlaybackScene? scene = null)
    {
        ArgumentNullException.ThrowIfNull(preprocess);
        return ReadCoreAsync(platform, selection, strength, mode, notify, preprocess, token, scene);
    }

    private static async IAsyncEnumerable<TheaterAudioBlock> ReadCoreAsync(
        IAudioSourceCatalog platform, CaptureSelection selection, float strength,
        TheaterSurroundMode mode, Action<TheaterCaptureReading> notify,
        Func<TheaterAudioBlock, TheaterAudioBlock>? preprocess, [EnumeratorCancellation] CancellationToken token,
        TheaterPlaybackScene? scene = null)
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
            Func<TheaterAudioBlock, TheaterAudioBlock> process = scene is null
                ? new TheaterSurroundProcessor(strength, mode).Process : scene.Process;
            TheaterChannel[] stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];
            var peaks = new float[2];
            var busPeaks = new float[8];
            long sample = 0, inputFlags = 0, overruns = 0;
            double maximumProcessing = 0, windowProcessingPeak = 0;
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
                if (frame.CaptureDiscontinuity) inputFlags++;
                overruns = dropped;
                var source = new TheaterAudioBlock(sample, stereo, pcm, gap);
                var block = process(WindowsTheaterCapture.ApplyPreprocess(source, preprocess));
                sample += block.FrameCount;
                for (var i = 0; i < block.InterleavedSamples.Length; i++)
                    busPeaks[i % 8] = Math.Max(busPeaks[i % 8], Math.Abs(block.InterleavedSamples[i]));
                windowProcessingPeak = Math.Max(windowProcessingPeak, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                maximumProcessing = Math.Max(maximumProcessing, windowProcessingPeak);
                if (meter.ElapsedMilliseconds >= 200)
                {
                    notify(new(48000, 16, 3, stereo, peaks.ToArray(), inputFlags + overruns, 0, maximumProcessing)
                        { BusPeaks = busPeaks.ToArray(), AmbienceTarget = block.AmbienceTarget,
                            WindowProcessingPeakMilliseconds = windowProcessingPeak,
                            InputDiscontinuityFlags = inputFlags, DroppedCaptureBlocks = overruns });
                    windowProcessingPeak = 0;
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
