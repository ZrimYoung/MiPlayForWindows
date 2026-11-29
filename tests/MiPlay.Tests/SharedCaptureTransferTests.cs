using DLNACast.Core.Audio;

namespace MiPlay.Tests;

public sealed class SharedCaptureTransferTests
{
    [Fact]
    public async Task CaptureTransferDrainsBurstsWithoutASecondClockAndRetainsTiming()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        var waiting = buffer.ReadCapturedFrameAsync(default).AsTask();
        Assert.False(waiting.IsCompleted);
        var bytes = new byte[buffer.FrameByteCount];
        bytes[0] = 7;
        buffer.Write(bytes, 123, captureDiscontinuity: true);
        var first = await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(123UL, first.PresentationTimeMicroseconds);
        Assert.True(first.CaptureDiscontinuity);
        for (var i = 0; i < 3; i++) { bytes[0] = (byte)i; buffer.Write(bytes, (ulong)i + 200); }
        for (var i = 0; i < 3; i++)
        {
            var read = buffer.ReadCapturedFrameAsync(default);
            Assert.True(read.IsCompletedSuccessfully);
            Assert.Equal((byte)i, (await read).Bytes[0]);
        }
        Assert.Equal(0, buffer.Underruns);
    }

    [Fact]
    public async Task CaptureTransferRemainsBoundedAndCompletionWakesItsReader()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac, maximumMilliseconds: 44);
        var bytes = new byte[buffer.FrameByteCount];
        for (var i = 0; i < 4; i++) { bytes[0] = (byte)i; buffer.Write(bytes); }
        Assert.Equal(2, buffer.Overruns);
        Assert.Equal(2, (await buffer.ReadCapturedFrameAsync(default)).Bytes[0]);
        Assert.Equal(3, (await buffer.ReadCapturedFrameAsync(default)).Bytes[0]);
        var waiting = buffer.ReadCapturedFrameAsync(default).AsTask();
        buffer.Complete();
        await Assert.ThrowsAsync<EndOfStreamException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(1)));
    }
}
