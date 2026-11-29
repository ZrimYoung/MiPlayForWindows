using System.Runtime.CompilerServices;
using MiPlay.Core.Audio;

namespace MiPlay.Windows;

/// <summary>Sends a short tone to each selected side without restarting the output session.</summary>
internal sealed class TheaterAuditionSignal
{
    private static readonly IReadOnlyList<TheaterChannel> Channels =
        Array.AsReadOnly(new[] { TheaterChannel.FrontLeft, TheaterChannel.FrontRight });
    private int side = -1;

    internal void SelectSide(bool right) => Volatile.Write(ref side, right ? 1 : 0);

    internal async IAsyncEnumerable<TheaterAudioBlock> ReadAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        const int rate = TheaterAudioBlock.SampleRate;
        const int block = rate / 50;
        const int pulseSpacing = rate / 4;
        const int pulseLength = rate / 12;
        int previousSide = -1;
        long sideStart = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (long first = 0; await timer.WaitForNextTickAsync(token).ConfigureAwait(false); first += block)
        {
            var selected = Volatile.Read(ref side);
            if (selected != previousSide)
            {
                previousSide = selected;
                sideStart = first;
            }
            var samples = new float[block * Channels.Count];
            if (selected >= 0 && first - sideStart < pulseSpacing + pulseLength)
            {
                double frequency = selected == 0 ? 680 : 880;
                for (var frame = 0; frame < block; frame++)
                {
                    var elapsed = first + frame - sideStart;
                    var pulse = elapsed < pulseSpacing ? elapsed : elapsed - pulseSpacing;
                    if (pulse >= pulseLength) continue;
                    var envelope = Math.Min(1, Math.Min(pulse, pulseLength - pulse) / 200f);
                    samples[frame * Channels.Count + selected] = .06f * envelope * (float)Math.Sin(frequency * Math.Tau * pulse / rate);
                }
            }
            yield return new(first, Channels, samples);
        }
    }
}
