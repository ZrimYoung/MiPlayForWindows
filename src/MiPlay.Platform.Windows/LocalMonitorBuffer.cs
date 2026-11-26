using NAudio.Utils;
using NAudio.Wave;

namespace MiPlay.Platform.Windows;

/// <summary>Bounds hardware clock drift and keeps a slow local monitor out of the casting path.</summary>
internal sealed class LocalMonitorBuffer(WaveFormat format) : IWaveProvider
{
    private readonly object gate = new();
    private readonly int capacity = format.SampleRate * format.BlockAlign / 10;
    private readonly CircularBuffer samples = new(format.SampleRate * format.BlockAlign / 10);
    public WaveFormat WaveFormat => format;

    public void Write(byte[] input, int count)
    {
        var skip = Math.Max(0, count - capacity);
        lock (gate)
        {
            var overflow = samples.Count + count - skip - capacity;
            if (overflow > 0) samples.Advance(overflow);
            samples.Write(input, skip, count - skip);
        }
    }

    public int Read(byte[] output, int offset, int count)
    {
        int read;
        lock (gate) read = samples.Read(output, offset, count);
        if (read < count) Array.Clear(output, offset + read, count - read);
        return count;
    }
}
