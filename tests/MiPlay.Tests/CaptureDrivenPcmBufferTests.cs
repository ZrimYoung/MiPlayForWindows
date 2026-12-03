using DLNACast.Core.Audio;
using System.Diagnostics;

namespace MiPlay.Tests;

public sealed class CaptureDrivenPcmBufferTests
{
    [Fact]
    public async Task AvailableCaptureDrainsImmediatelyWithoutASecondClock()
    {
        await using var buffer = CreateBuffer();
        for (var i = 0; i < 4; i++)
            buffer.Write(Frame(buffer, (byte)(i + 1)), (ulong)(1000 + i * 21333), captureDiscontinuity: i == 2);

        for (var i = 0; i < 4; i++)
        {
            var read = buffer.ReadCapturedFrameOrSilenceAsync(default);
            Assert.True(read.IsCompletedSuccessfully);
            var frame = await read;
            Assert.Equal(i + 1, frame.Bytes[0]);
            Assert.Equal((ulong)(1000 + i * 21333), frame.PresentationTimeMicroseconds);
            Assert.Equal(i == 2, frame.CaptureDiscontinuity);
            Assert.False(frame.IsBufferUnderrunSilence);
        }
        Assert.Equal(0, buffer.Overruns);
        Assert.Equal(0, buffer.Underruns);
    }

    [Fact]
    public async Task EncoderPauseCanDrainArrivalBurstWithoutAccumulatingAnotherFrameDelay()
    {
        await using var buffer = CreateBuffer();
        for (var cycle = 0; cycle < 3; cycle++)
        {
            // Simulate a consumer returning after an encoder/backpressure pause.
            // The real capture supplied these three frames while it was away.
            for (var i = 0; i < 3; i++)
                buffer.Write(Frame(buffer, (byte)(cycle * 3 + i + 1)), (ulong)(cycle * 100000 + i * 21333));
            await Task.Delay(70);
            for (var i = 0; i < 3; i++)
            {
                var read = buffer.ReadCapturedFrameOrSilenceAsync(default);
                Assert.True(read.IsCompletedSuccessfully);
                Assert.Equal(cycle * 3 + i + 1, (await read).Bytes[0]);
            }
            Assert.Equal(0, buffer.BufferedMilliseconds);
        }
        Assert.Equal(0, buffer.Overruns);
        Assert.Equal(0, buffer.Underruns);
    }

    [Fact]
    public async Task WaitingEmptySourceWakesForCaptureAndPreservesItsTimestamp()
    {
        await using var buffer = CreateBuffer();
        var read = buffer.ReadCapturedFrameOrSilenceAsync(default).AsTask();
        Assert.False(read.IsCompleted);
        buffer.Write(Frame(buffer, 9), 123456, captureDiscontinuity: true);
        var frame = await read.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(9, frame.Bytes[0]);
        Assert.Equal(123456UL, frame.PresentationTimeMicroseconds);
        Assert.True(frame.CaptureDiscontinuity);
        Assert.Equal(0, buffer.Underruns);
    }

    [Fact]
    public async Task EmptySourceSuppliesPacedSilenceAndCancellationUnblocksTheNextWait()
    {
        await using var buffer = CreateBuffer();
        var first = buffer.ReadCapturedFrameOrSilenceAsync(default).AsTask();
        Assert.False(first.IsCompleted);
        var silence = await first.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(silence.IsBufferUnderrunSilence);
        Assert.All(silence.Bytes, sample => Assert.Equal(0, sample));
        Assert.Equal(1, buffer.Underruns);
        using var stopped = new CancellationTokenSource();
        var next = buffer.ReadCapturedFrameOrSilenceAsync(stopped.Token).AsTask();
        Assert.False(next.IsCompleted);
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, buffer.Underruns);
    }

    [Fact]
    public async Task CompletionWakesAnEmptyCaptureReader()
    {
        await using var buffer = CreateBuffer();
        var read = buffer.ReadCapturedFrameOrSilenceAsync(default).AsTask();
        Assert.False(read.IsCompleted);
        buffer.Complete();
        await Assert.ThrowsAsync<EndOfStreamException>(() => read.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task CallbackPacketizationAt44100DoesNotInsertExtraSilentFrames()
    {
        await using var buffer = CreateBuffer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        const int callbackCount = 40;
        const int sourceSamplesPerCallback = 512;
        var expectedFrames = callbackCount * sourceSamplesPerCallback * 48000L / 44100 / 1024;
        var producer = new Thread(() =>
        {
            var origin = Stopwatch.GetTimestamp();
            long deliveredFrames = 0;
            for (var callback = 1; callback <= callbackCount && !timeout.IsCancellationRequested; callback++)
            {
                var target = origin + (long)(callback * sourceSamplesPerCallback * (double)Stopwatch.Frequency / 44100);
                while (Stopwatch.GetTimestamp() < target && !timeout.IsCancellationRequested) Thread.Sleep(1);
                if (timeout.IsCancellationRequested) break;
                var availableFrames = callback * sourceSamplesPerCallback * 48000L / 44100 / 1024;
                while (deliveredFrames < availableFrames)
                {
                    deliveredFrames++;
                    buffer.Write(Frame(buffer, (byte)deliveredFrames), (ulong)(deliveredFrames * 1024 * 1000000 / 48000));
                }
            }
        }) { IsBackground = true };
        producer.Start();
        try
        {
            for (var frame = 1; frame <= expectedFrames; frame++)
            {
                var captured = await buffer.ReadCapturedFrameOrSilenceAsync(timeout.Token);
                Assert.False(captured.IsBufferUnderrunSilence);
                Assert.Equal(frame, captured.Bytes[0]);
            }
            Assert.Equal(0, buffer.Underruns);
            Assert.Equal(0, buffer.Overruns);
        }
        finally { timeout.Cancel(); producer.Join(); }
    }

    private static PcmFrameBuffer CreateBuffer() => new(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
    private static byte[] Frame(PcmFrameBuffer buffer, byte value) => Enumerable.Repeat(value, buffer.FrameByteCount).ToArray();
}
