using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class SharedCaptureBatchTests
{
    [Fact]
    public async Task HundredMillisecondCaptureBatchesKeepEverySampleAcrossSharedTap()
    {
        using var physical = new BatchedPlatform(initialSamples: 4_800);
        await using var shared = new SharedDesktopAudioPlatform(physical);
        await using var subscription = shared.CreateCapture(new CaptureSelection.SystemMix("test", "test"));
        await using var destination = new PcmFrameBuffer(AudioChannelRoute.Stereo,
            PcmFrameFormat.MiPlayAac, maximumMilliseconds: 1_000);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        // StartAsync delivers one complete 100 ms callback before the shared
        // pump can read. This reproduces callback batching without a device,
        // timer races, or capturing any user audio.
        await subscription.StartAsync(destination, timeout.Token);
        Assert.Equal(0, physical.Capture!.Destination!.Overruns);
        var frames = new List<PcmFrameRead>();
        await ReadSignalFramesAsync(destination, frames, 4, timeout.Token);
        physical.Capture.EmitSamples(4_800);
        Assert.Equal(0, physical.Capture.Destination.Overruns);
        await ReadSignalFramesAsync(destination, frames, 9, timeout.Token);

        for (var index = 0; index < frames.Count; index++)
        {
            Assert.All(frames[index].Bytes, value => Assert.Equal((byte)(index + 1), value));
            Assert.False(frames[index].CaptureDiscontinuity);
        }
        Assert.Equal(0, destination.Overruns);
        Assert.Single(physical.Captures);
    }

    [Fact]
    public async Task FirstFrameIsForwardedWithoutPrefillingTheBurstCapacity()
    {
        using var physical = new BatchedPlatform(initialSamples: 1_024);
        await using var shared = new SharedDesktopAudioPlatform(physical);
        await using var subscription = shared.CreateCapture(new CaptureSelection.SystemMix("test", "test"));
        await using var destination = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        await subscription.StartAsync(destination, default);

        // The pump forwards the first captured frame synchronously before its
        // next capture read; burst capacity is not a playback prefill target.
        Assert.True(destination.BufferedMilliseconds > 0);
        var frame = await destination.ReadFrameWithTimingOrSilenceAsync(default);
        Assert.All(frame.Bytes, value => Assert.Equal((byte)1, value));
    }

    [Fact]
    public async Task EmptyCaptureWaitsForRealSamplesInsteadOfAddingItsOwnSilence()
    {
        using var physical = new BatchedPlatform(initialSamples: 0);
        await using var shared = new SharedDesktopAudioPlatform(physical);
        await using var subscription = shared.CreateCapture(new CaptureSelection.SystemMix("test", "test"));
        await using var destination = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await subscription.StartAsync(destination, timeout.Token);

        Assert.Equal(0, destination.BufferedMilliseconds);
        Assert.Equal(0, physical.Capture!.Destination!.Underruns);
        var waiting = destination.ReadCapturedFrameAsync(timeout.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        physical.Capture.EmitSamples(1_024);
        var frame = await waiting;
        Assert.All(frame.Bytes, value => Assert.Equal((byte)1, value));
        Assert.Equal(0, physical.Capture.Destination.Underruns);
    }

    [Fact]
    public async Task CapturedBurstDrainsImmediatelyWithItsOriginalTimestamps()
    {
        using var physical = new BatchedPlatform(initialSamples: 4_800);
        await using var shared = new SharedDesktopAudioPlatform(physical);
        await using var subscription = shared.CreateCapture(new CaptureSelection.SystemMix("test", "test"));
        await using var destination = new PcmFrameBuffer(AudioChannelRoute.Stereo,
            PcmFrameFormat.MiPlayAac, maximumMilliseconds: 1_000);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await subscription.StartAsync(destination, timeout.Token);

        Assert.Equal(0, physical.Capture!.Destination!.BufferedMilliseconds);
        for (var index = 0; index < 4; index++)
        {
            var read = destination.ReadCapturedFrameAsync(timeout.Token);
            Assert.True(read.IsCompletedSuccessfully);
            var frame = await read;
            Assert.All(frame.Bytes, value => Assert.Equal((byte)(index + 1), value));
            Assert.Equal(1_000_000UL + (ulong)index * 1_024 * 1_000_000 / 48_000,
                frame.PresentationTimeMicroseconds);
        }
        Assert.Equal(0, physical.Capture.Destination.Underruns);
        Assert.Equal(0, destination.Underruns);
    }

    private static async Task ReadSignalFramesAsync(PcmFrameBuffer buffer, List<PcmFrameRead> frames,
        int count, CancellationToken token)
    {
        while (frames.Count < count)
        {
            var frame = await buffer.ReadFrameWithTimingOrSilenceAsync(token);
            if (frame.Bytes[0] != 0) frames.Add(frame);
        }
    }

    private sealed class BatchedPlatform(int initialSamples) : IDesktopAudioPlatform
    {
        public List<BatchedCapture> Captures { get; } = [];
        public BatchedCapture? Capture => Captures.SingleOrDefault();
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => new("test", "test");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [GetDefaultOutputDevice()];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public IAudioCaptureSource CreateCapture(CaptureSelection selection)
        {
            var capture = new BatchedCapture(selection, initialSamples);
            Captures.Add(capture);
            return capture;
        }
        public void Dispose() { }
    }

    private sealed class BatchedCapture(CaptureSelection selection, int initialSamples) : IAudioCaptureSource
    {
        private PcmFrameAssembler? assembler;
        private int totalBytes;
        private ulong elapsedNanoseconds = 1_000_000_000;
        public PcmFrameBuffer? Destination { get; private set; }
        public CaptureSelection Selection => selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, totalBytes);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            Destination = destination;
            assembler = new PcmFrameAssembler(destination);
            IsRunning = true;
            EmitSamples(initialSamples);
            return Task.CompletedTask;
        }
        public void EmitSamples(int samples)
        {
            var bytes = new byte[samples * 4];
            for (var index = 0; index < bytes.Length; index++)
                bytes[index] = checked((byte)((totalBytes + index) / PcmFrameFormat.MiPlayAac.BytesPerFrame + 1));
            totalBytes += bytes.Length;
            elapsedNanoseconds += checked((ulong)samples * 1_000_000_000 / 48_000);
            assembler!.Push(bytes, elapsedNanoseconds);
        }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }
}
