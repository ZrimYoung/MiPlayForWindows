using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterCaptureProcessingTests
{
    [Fact]
    public async Task ApplicationProcessingReceivesRawStereoExactlyOnceBeforeSurround()
    {
        var capture = new SyntheticCapture();
        var platform = new SyntheticPlatform(capture);
        var calls = 0;
        TheaterAudioBlock Process(TheaterAudioBlock source)
        {
            calls++;
            Assert.Equal<TheaterChannel>([TheaterChannel.FrontLeft, TheaterChannel.FrontRight], source.Channels);
            Assert.Equal(1024, source.FrameCount);
            Assert.Equal((calls - 1) * 1024, source.FirstSample);
            Assert.Equal(calls == 2, source.Discontinuity);
            Assert.Equal(.25f, source.InterleavedSamples[0]);
            Assert.Equal(-.125f, source.InterleavedSamples[1]);
            return source with { InterleavedSamples = source.InterleavedSamples.Select(value => value * 2).ToArray() };
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var reader = WindowsTheaterApplicationCapture.ReadProcessedAsync(platform,
            capture.Selection, 1, TheaterSurroundMode.All, _ => { }, Process, timeout.Token).GetAsyncEnumerator())
        {
            for (var index = 0; index < 2; index++)
            {
                Assert.True(await reader.MoveNextAsync());
                var output = reader.Current;
                Assert.Equal(8, output.Channels.Count);
                Assert.Equal(.5f, output.InterleavedSamples[0]);
                Assert.Equal(-.25f, output.InterleavedSamples[1]);
                Assert.Contains(output.InterleavedSamples.Where((_, sample) => sample % 8 is 4 or 5), value => value != 0);
            }
        }
        Assert.Equal(2, calls);
        Assert.Equal(1, platform.CreateCalls);
        Assert.Equal(1, capture.Disposals);
        Assert.Equal(0, capture.Subscribers);
    }

    [Fact]
    public async Task AProcessingFailureIsPropagatedAndDisposesTheCapture()
    {
        var capture = new SyntheticCapture();
        var platform = new SyntheticPlatform(capture);
        var failure = new IOException("synthetic preprocessing failure");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var reader = WindowsTheaterApplicationCapture.ReadProcessedAsync(platform,
            new AudioSourceItem("app", "test application", 123), 0, TheaterSurroundMode.Original,
            _ => { }, _ => throw failure, timeout.Token).GetAsyncEnumerator())
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(async () => await reader.MoveNextAsync()));
        Assert.Equal(1, capture.Disposals);
        Assert.Equal(0, capture.Subscribers);
    }

    [Fact]
    public void ProcessingPreservesIndependentRawMultichannelSlots()
    {
        var expected = Enumerable.Range(1, 8).Select(value => value / 16f).ToArray();
        var source = new TheaterAudioBlock(48000, TheaterAudioBlock.Surround71Layout, expected, true);
        var calls = 0;
        var processed = WindowsTheaterCapture.ApplyPreprocess(source, input =>
        {
            calls++;
            Assert.Same(source, input);
            return input with { InterleavedSamples = input.InterleavedSamples.Select(value => value * 1.5f).ToArray() };
        });
        Assert.Equal(expected.Select(value => value * 1.5f), processed.InterleavedSamples);
        Assert.Equal(expected, source.InterleavedSamples);
        Assert.Equal(source.FirstSample, processed.FirstSample);
        Assert.True(processed.Discontinuity);
        Assert.Same(source.Channels, processed.Channels);
        Assert.Equal(1, calls);
        Assert.Same(source, WindowsTheaterCapture.ApplyPreprocess(source, null));
    }

    [Theory]
    [InlineData("timeline")]
    [InlineData("length")]
    [InlineData("layout")]
    [InlineData("discontinuity")]
    [InlineData("null")]
    public void ProcessingCannotChangeCaptureTimingOrLayout(string change)
    {
        var source = new TheaterAudioBlock(48000, TheaterAudioBlock.Surround71Layout, new float[16], true);
        Assert.Throws<InvalidDataException>(() => WindowsTheaterCapture.ApplyPreprocess(source, input => change switch
        {
            "timeline" => input with { FirstSample = 48001 },
            "length" => input with { InterleavedSamples = new float[24] },
            "layout" => input with { Channels = input.Channels.Reverse().ToArray() },
            "discontinuity" => input with { Discontinuity = false },
            _ => null!,
        }));
    }

    [Fact]
    public async Task ProcessingFailureReleasesTheVirtualRouteLease()
    {
        var acquisitions = 0;
        var releases = 0;
        async IAsyncEnumerable<TheaterAudioBlock> Source([EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return WindowsTheaterCapture.ApplyPreprocess(new(0, TheaterAudioBlock.Surround71Layout, new float[8]),
                _ => throw new InvalidDataException("synthetic processing failure"));
        }
        await using (var reader = WindowsTheaterCapture.ReadWithRouteLeaseAsync(Source(), () =>
            { acquisitions++; return new Lease(() => releases++); }).GetAsyncEnumerator())
            await Assert.ThrowsAsync<InvalidDataException>(async () => await reader.MoveNextAsync());
        Assert.Equal(1, acquisitions);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void MissingProcessingCallbackIsRejectedWithoutOpeningAnyCapture()
    {
        var platform = new SyntheticPlatform(new SyntheticCapture());
        Assert.Throws<ArgumentNullException>(() => WindowsTheaterCapture.ReadProcessedAsync("unused", 0, null!));
        Assert.Throws<ArgumentNullException>(() => WindowsTheaterCapture.ReadSystemProcessedAsync("unused", 0, null!));
        Assert.Throws<ArgumentNullException>(() => WindowsTheaterApplicationCapture.ReadProcessedAsync(platform,
            new CaptureSelection.Process(1, "unused"), 0, TheaterSurroundMode.Original, _ => { }, null!));
        Assert.Equal(0, platform.CreateCalls);
    }

    private sealed class Lease(Action dispose) : IDisposable
    { public void Dispose() => dispose(); }

    private sealed class SyntheticPlatform(SyntheticCapture capture) : IAudioSourceCatalog
    {
        internal int CreateCalls;
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) { CreateCalls++; return capture; }
    }

    private sealed class SyntheticCapture : IAudioCaptureSource
    {
        private EventHandler<Exception>? failed;
        internal int Disposals;
        internal int Subscribers;
        public CaptureSelection Selection { get; } = new CaptureSelection.Process(1, "test application");
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed
        { add { failed += value; Subscribers++; } remove { failed -= value; Subscribers--; } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            IsRunning = true;
            var pcm = new byte[destination.FrameByteCount];
            var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
            for (var frame = 0; frame < samples.Length / 2; frame++)
            { samples[frame * 2] = 8192; samples[frame * 2 + 1] = -4096; }
            destination.Write(pcm, 0);
            destination.Write(pcm, 21333, captureDiscontinuity: true);
            return Task.CompletedTask;
        }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposals++; IsRunning = false; return ValueTask.CompletedTask; }
    }
}
