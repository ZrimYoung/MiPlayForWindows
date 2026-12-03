using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterRawEndpointTests
{
    [Fact]
    public void RenderUsesSharedLoopbackAndRecordingKeepsItsCaptureFlags()
    {
        Assert.Equal(AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.Loopback,
            WindowsTheaterCapture.GetStreamFlags(DataFlow.Render, false));
        Assert.Equal(AudioClientStreamFlags.EventCallback, WindowsTheaterCapture.GetStreamFlags(DataFlow.Capture, false));
        Assert.Equal(AudioClientStreamFlags.EventCallback, WindowsTheaterCapture.GetStreamFlags(DataFlow.Capture, true));
        Assert.Throws<NotSupportedException>(() => WindowsTheaterCapture.GetStreamFlags(DataFlow.Render, true));
    }

    [Fact]
    public void RawEightChannelFloatPreservesIndependentSignalsAndReportsItsUnspecifiedMask()
    {
        var decoder = new TheaterPcmDecoder(WaveFormat.CreateIeeeFloatWaveFormat(48000, 8));
        Assert.Equal(0u, decoder.SourceMask); Assert.Equal(0x63Fu, decoder.Mask); Assert.True(decoder.LayoutAssumed);
        Assert.Equal(TheaterAudioBlock.Surround71Layout, decoder.Channels);
        var expected = Enumerable.Range(0, 32).SelectMany(frame => Enumerable.Range(1, 8)
            .Select(channel => (frame % 2 == 0 ? 1 : -1) * channel / 16f)).ToArray();
        var pointer = Marshal.AllocHGlobal(expected.Length * sizeof(float));
        try
        {
            Marshal.Copy(expected, 0, pointer, expected.Length);
            var decoded = decoder.Normalize(decoder.Decode(pointer, 32, false));
            var block = new TheaterSurroundProcessor(0, TheaterSurroundMode.Original)
                .Process(new(1234, decoder.Channels, decoded, true));
            Assert.Equal(32, block.FrameCount); Assert.Equal(1234, block.FirstSample); Assert.True(block.Discontinuity);
            Assert.Equal(expected, block.InterleavedSamples); Assert.Equal(8, block.Channels.Count);
            Assert.Equal(new float[32 * 8], decoder.Decode(0, 32, true));
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    [Fact]
    public void PhysicalSpeakerMaskAndExplicitSameCountLayoutArePreserved()
    {
        var unspecified = WaveFormat.CreateIeeeFloatWaveFormat(48000, 6);
        var physical = new TheaterPcmDecoder(unspecified, endpointSpeakers: 0x60F);
        Assert.Equal(0x60Fu, physical.Mask); Assert.False(physical.LayoutAssumed);
        Assert.Equal(TheaterChannel.SideLeft, physical.Channels[4]);
        var manual = new TheaterPcmDecoder(unspecified, explicitLayout: 0x3F);
        Assert.Equal(0x3Fu, manual.Mask); Assert.True(manual.LayoutAssumed);
        Assert.Throws<NotSupportedException>(() => new TheaterPcmDecoder(unspecified));
        Assert.Equal(0x63Fu, WindowsTheaterCapture.GetExplicitLoopbackLayout(8, TheaterCaptureMode.Exclusive71));
        Assert.Throws<NotSupportedException>(() => WindowsTheaterCapture.GetExplicitLoopbackLayout(2, TheaterCaptureMode.Exclusive71));
        Assert.Throws<NotSupportedException>(() => WindowsTheaterCapture.GetExplicitLoopbackLayout(8, TheaterCaptureMode.Exclusive51));
        Assert.Throws<NotSupportedException>(() => new TheaterPcmDecoder(WaveFormat.CreateIeeeFloatWaveFormat(48000, 16)));
    }

    [Fact]
    public void EightChannel24BitPcmKeepsAllSlotsAndPolarity()
    {
        var decoder = new TheaterPcmDecoder(new WaveFormatExtensible(48000, 24, 8, 0x63F));
        var expected = Enumerable.Range(1, 8).Select(value => value / 16f).ToArray();
        var bytes = new byte[8 * 3];
        for (var index = 0; index < 8; index++)
        {
            var value = (int)(expected[index] * 8388608);
            bytes[index * 3] = (byte)value; bytes[index * 3 + 1] = (byte)(value >> 8); bytes[index * 3 + 2] = (byte)(value >> 16);
        }
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); Assert.Equal(expected, decoder.Decode(pointer, 1, false)); }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VirtualRouteLeaseIsLazyAndReleasedOnStopOrCaptureFailure(bool fail)
    {
        var acquired = 0; var restored = 0;
        var block = new TheaterAudioBlock(0, TheaterAudioBlock.Surround71Layout, new float[16], true);
        async IAsyncEnumerable<TheaterAudioBlock> Source([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return block;
            await Task.Yield(); token.ThrowIfCancellationRequested();
            if (fail) throw new IOException("synthetic capture failure");
        }
        var input = WindowsTheaterCapture.ReadWithRouteLeaseAsync(Source(), () =>
        { acquired++; return new Lease(() => restored++); });
        Assert.Equal(0, acquired);
        await using (var iterator = input.GetAsyncEnumerator())
        {
            Assert.True(await iterator.MoveNextAsync()); Assert.Same(block, iterator.Current); Assert.Equal(1, acquired);
            if (fail) await Assert.ThrowsAsync<IOException>(async () => await iterator.MoveNextAsync());
        }
        Assert.Equal(1, restored);
    }

    private sealed class Lease(Action dispose) : IDisposable
    { public void Dispose() => dispose(); }

    [Fact]
    public async Task CanceledStartDoesNotAcquireVirtualRoute()
    {
        var acquired = 0;
        async IAsyncEnumerable<TheaterAudioBlock> Source()
        {
            await Task.Yield();
            yield return new(0, TheaterAudioBlock.Surround71Layout, new float[8]);
        }
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await using (var canceled = WindowsTheaterCapture.ReadWithRouteLeaseAsync(Source(),
            () => { acquired++; return new Lease(() => { }); }, cancellation.Token).GetAsyncEnumerator())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled.MoveNextAsync());
        Assert.Equal(0, acquired);
    }

    [Fact]
    public async Task SlowRouteProbeDoesNotBlockPcmAndExternalChangeCancelsThePendingRead()
    {
        var samples = System.Threading.Channels.Channel.CreateUnbounded<TheaterAudioBlock>();
        var clock = new ProbeTimeProvider();
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishProbe = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var released = 0;
        var probes = 0;
        var lease = new WindowsDefaultRouteLease(null, () =>
        {
            Interlocked.Increment(ref probes);
            probeEntered.TrySetResult();
            finishProbe.Wait(timeout.Token);
            return false;
        }, () => Interlocked.Increment(ref released));

        async IAsyncEnumerable<TheaterAudioBlock> Source([EnumeratorCancellation] CancellationToken token = default)
        {
            for (var i = 0; ; i++)
            {
                if (i == 3) sourceWaiting.TrySetResult();
                yield return await samples.Reader.ReadAsync(token);
            }
        }

        await using (var reader = WindowsTheaterCapture.ReadWithRouteLeaseAsync(Source(), () => lease,
            timeout.Token, timeProvider: clock).GetAsyncEnumerator())
        {
            Task? pulse = null;
            try
            {
                samples.Writer.TryWrite(new(0, TheaterAudioBlock.Surround71Layout, new float[8]));
                Assert.True(await reader.MoveNextAsync());
                Assert.Equal(0, Volatile.Read(ref probes));

                pulse = Task.Run(() => clock.PulseAsync(timeout.Token));
                await probeEntered.Task.WaitAsync(timeout.Token);
                for (var i = 1; i <= 2; i++)
                {
                    samples.Writer.TryWrite(new(i, TheaterAudioBlock.Surround71Layout, new float[8]));
                    Assert.True(await reader.MoveNextAsync());
                    Assert.Equal(i, reader.Current.FirstSample);
                }

                var pending = reader.MoveNextAsync().AsTask();
                await sourceWaiting.Task.WaitAsync(timeout.Token);
                Assert.False(pending.IsCompleted);
                finishProbe.Set();
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
            }
            finally
            {
                finishProbe.Set();
                if (pulse is not null) await pulse;
            }
        }
        Assert.Equal(1, Volatile.Read(ref probes));
        Assert.Equal(1, Volatile.Read(ref released));
    }

    private sealed class ProbeTimeProvider : TimeProvider
    {
        private readonly TaskCompletionSource<ProbeTimer> created = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ProbeTimer(callback, state);
            created.SetResult(timer);
            return timer;
        }

        internal async Task PulseAsync(CancellationToken token) => (await created.Task.WaitAsync(token)).Pulse();

        private sealed class ProbeTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            internal void Pulse() { if (!Volatile.Read(ref disposed)) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Volatile.Read(ref disposed);
            public void Dispose() => Volatile.Write(ref disposed, true);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
