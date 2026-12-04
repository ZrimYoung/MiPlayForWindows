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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveSurroundChangesUseOneApplicationCaptureAndPreserveEverySourceFrame(bool applicationItemOverload)
    {
        var capture = new SyntheticCapture(blocks: 10, varyingSignal: true);
        var platform = new SyntheticPlatform(capture);
        var scene = new TheaterPlaybackScene(true, 1, TheaterSurroundMode.Original);
        var originals = new List<TheaterAudioBlock>();
        var rendered = new List<TheaterAudioBlock>();
        TheaterAudioBlock Preprocess(TheaterAudioBlock source)
        {
            Assert.Equal(originals.Count * 1024, source.FirstSample);
            Assert.Equal(1024, source.FrameCount);
            Assert.Equal<TheaterChannel>([TheaterChannel.FrontLeft, TheaterChannel.FrontRight], source.Channels);
            Assert.False(source.Discontinuity);
            originals.Add(source);
            return source with { InterleavedSamples = source.InterleavedSamples.Select(sample => sample * 1.5f).ToArray() };
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = applicationItemOverload
            ? WindowsTheaterApplicationCapture.ReadProcessedAsync(platform, new AudioSourceItem("123", "test application", 123),
                0, TheaterSurroundMode.Original, _ => { }, Preprocess, timeout.Token, scene)
            : WindowsTheaterApplicationCapture.ReadProcessedAsync(platform, capture.Selection,
                0, TheaterSurroundMode.Original, _ => { }, Preprocess, timeout.Token, scene);
        await using (var reader = stream.GetAsyncEnumerator())
        {
            for (var index = 0; index < 10; index++)
            {
                if (index == 1) scene.RequestSurround(1, TheaterSurroundMode.All);
                if (index == 4) scene.RequestSurround(.2f, TheaterSurroundMode.All);
                if (index == 7) scene.RequestSurround(1, TheaterSurroundMode.Original);
                if (index > 0) capture.WriteNext();
                Assert.True(await reader.MoveNextAsync());
                var output = reader.Current;
                rendered.Add(output);
                Assert.Equal(index * 1024, output.FirstSample);
                Assert.Equal(1024, output.FrameCount);
                Assert.Equal(TheaterAudioBlock.Surround71Layout, output.Channels);
                Assert.False(output.Discontinuity);
                Assert.Equal(1, output.ModeBlend!.GetCinemaWeight(output.FrameCount - 1));
                for (var frame = 0; frame < output.FrameCount; frame++)
                {
                    Assert.Equal(originals[index].InterleavedSamples[frame * 2] * 1.5f,
                        output.InterleavedSamples[frame * 8]);
                    Assert.Equal(originals[index].InterleavedSamples[frame * 2 + 1] * 1.5f,
                        output.InterleavedSamples[frame * 8 + 1]);
                    foreach (var channel in new[] { 2, 3, 6, 7 }) Assert.Equal(0, output.InterleavedSamples[frame * 8 + channel]);
                }
                Assert.Equal(1, platform.CreateCalls);
                Assert.Equal(0, capture.Disposals);
            }
        }

        Assert.Equal(0, RearRms(rendered[0]));
        var full = RearRms(rendered[3]);
        Assert.InRange(full, .01, .5);
        Assert.InRange(RearRms(rendered[6]) / full, .19, .21);
        Assert.Equal(0, RearRms(rendered[9]));
        Assert.Equal(10, originals.Count);
        Assert.Equal(1, platform.CreateCalls);
        Assert.Equal(1, capture.Disposals);
        Assert.Equal(0, capture.Subscribers);

        static double RearRms(TheaterAudioBlock block) => Math.Sqrt(block.InterleavedSamples
            .Where((_, index) => index % 8 is 4 or 5).Average(sample => (double)sample * sample));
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

    private sealed class SyntheticCapture(int blocks = 2, bool varyingSignal = false) : IAudioCaptureSource
    {
        private EventHandler<Exception>? failed;
        private PcmFrameBuffer? destination;
        private int nextBlock;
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
            this.destination = destination;
            // Advance the live test one capture frame at a time, rather than overflowing its
            // bounded 160 ms queue before the enumerator can consume the first frame.
            for (var block = 0; block < (varyingSignal ? 1 : blocks); block++) WriteNext();
            return Task.CompletedTask;
        }
        internal void WriteNext()
        {
            Assert.True(IsRunning);
            Assert.NotNull(destination);
            Assert.InRange(nextBlock, 0, blocks - 1);
            var block = nextBlock++;
            var pcm = new byte[destination.FrameByteCount];
            var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
            for (var frame = 0; frame < samples.Length / 2; frame++)
            {
                var signal = varyingSignal ? Math.Sin(2 * Math.PI * 1500 *
                    (block * (samples.Length / 2) + frame) / TheaterAudioBlock.SampleRate) : 1;
                samples[frame * 2] = (short)Math.Round(8192 * signal);
                samples[frame * 2 + 1] = (short)Math.Round(-4096 * signal);
            }
            destination.Write(pcm, (ulong)block * 21333, captureDiscontinuity: !varyingSignal && block == 1);
        }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposals++; IsRunning = false; return ValueTask.CompletedTask; }
    }
}
