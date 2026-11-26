using MiPlay.Platform.Windows;
using NAudio.Wave;

namespace MiPlay.Windows.Audio.Tests;

public sealed class LocalMonitorBufferTests
{
    [Fact]
    public void SlowMonitorDropsOldestSamplesAndRecoversAtLatestAudio()
    {
        var format = new WaveFormat(48_000, 16, 2);
        var capacity = format.AverageBytesPerSecond / 10;
        var buffer = new LocalMonitorBuffer(format);
        var oldAudio = new byte[capacity];
        var newAudio = new byte[capacity / 2];
        Array.Fill(oldAudio, (byte)1);
        Array.Fill(newAudio, (byte)2);
        buffer.Write(oldAudio, oldAudio.Length);
        buffer.Write(newAudio, newAudio.Length);
        var output = new byte[capacity + 4];
        Assert.Equal(output.Length, buffer.Read(output, 0, output.Length));
        Assert.All(output[..newAudio.Length], value => Assert.Equal(1, value));
        Assert.All(output[newAudio.Length..capacity], value => Assert.Equal(2, value));
        Assert.All(output[capacity..], value => Assert.Equal(0, value));
    }
}
