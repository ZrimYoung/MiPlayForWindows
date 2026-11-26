using System.Runtime.InteropServices;
using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;
using NAudio.Wave;
using Xunit;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterPcmTests
{
    [Theory]
    [InlineData(6, 0x3F, TheaterChannel.BackLeft)]
    [InlineData(6, 0x60F, TheaterChannel.SideLeft)]
    [InlineData(8, 0x63F, TheaterChannel.BackLeft)]
    public void PcmDecoderPreservesWindowsChannelOrder(int channels, int mask, TheaterChannel fifth)
    {
        var format = new WaveFormatExtensible(48_000, 16, channels, mask);
        var decoder = new TheaterPcmDecoder(format);
        Assert.Equal((uint)mask, decoder.Mask);
        Assert.Equal(TheaterChannel.LowFrequency, decoder.Channels[3]);
        Assert.Equal(fifth, decoder.Channels[4]);
        var input = Enumerable.Range(1, channels).Select(i => (short)(i * 1_024)).ToArray();
        var pointer = Marshal.AllocHGlobal(input.Length * 2);
        try
        {
            Marshal.Copy(input, 0, pointer, input.Length);
            Assert.Equal(input.Select(i => i / 32768f), decoder.Decode(pointer, 1, false));
            Assert.All(decoder.Decode(0, 1, true), value => Assert.Equal(0f, value));
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [Fact]
    public void ResamplingKeepsSilentChannelsIndependent()
    {
        var decoder = new TheaterPcmDecoder(new WaveFormatExtensible(44_100, 16, 8, 0x63F));
        int outputFrames = 0;
        int nonzero = 0;
        for (int packet = 0; packet < 100; packet++)
        {
            var samples = new float[441 * 8];
            for (var sample = 441 * packet; sample < 441 * (packet + 1); sample++)
                samples[(sample % 441) * 8 + 6] = (float)Math.Sin(sample * 2 * Math.PI * 997 / 44_100);
            var output = decoder.Normalize(samples);
            outputFrames += output.Length / 8;
            for (int i = 0; i < output.Length; i++)
            {
                if (i % 8 != 6) Assert.Equal(0f, output[i]);
                else if (Math.Abs(output[i]) > 0.1f) nonzero++;
            }
        }
        Assert.InRange(outputFrames, 47_900, 48_001);
        Assert.True(nonzero > 40_000);
    }

    [Fact]
    public void SurroundKeepsFrontsAndSuppressesCenteredAudio()
    {
        TheaterChannel[] stereo = [TheaterChannel.FrontLeft, TheaterChannel.FrontRight];
        var native = new TheaterAudioBlock(1024, stereo, [.5f, .5f, 1f, -1f], true);
        var cut = new TheaterSurroundProcessor(0).Process(native);
        Assert.Equal<float>([.5f, .5f, 0, 0, 0, 0, 0, 0, 1, -1, 0, 0, 0, 0, 0, 0], cut.InterleavedSamples);
        var ambient = new TheaterSurroundProcessor(1).Process(native);
        Assert.Equal(1024, ambient.FirstSample);
        Assert.True(ambient.Discontinuity);
        Assert.Same(TheaterAudioBlock.Surround71Layout, ambient.Channels);
        Assert.Equal<float>([.5f, .5f, 0, 0, 0, 0, 0, 0, 1, -1, 0, 0], ambient.InterleavedSamples[..12]);
        Assert.InRange(ambient.InterleavedSamples[12], .1f, 1f);
        Assert.InRange(Math.Abs(ambient.InterleavedSamples[13]), .1f, 1f);
    }
}
