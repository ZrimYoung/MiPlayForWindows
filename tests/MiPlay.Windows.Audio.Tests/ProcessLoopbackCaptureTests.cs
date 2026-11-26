using System.Runtime.InteropServices;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace MiPlay.Windows.Audio.Tests;

public sealed class ProcessLoopbackCaptureTests
{
    [Fact]
    public void ReusedScratchClipsSamplesAndClearsSilentPackets()
    {
        float[] samples = [1.5f, -1.5f, 0.5f, -0.5f];
        var data = Marshal.AllocCoTaskMem(samples.Length * sizeof(float));
        try
        {
            Marshal.Copy(samples, 0, data, samples.Length);
            using var scratch = new ProcessLoopbackCaptureSource.PcmPacketScratch();

            Assert.Equal(new short[] { 32767, -32767, 16384, -16384 },
                MemoryMarshal.Cast<byte, short>(scratch.Convert(data, 2, silent: false)).ToArray());
            Assert.Equal(new short[] { 0, 0 },
                MemoryMarshal.Cast<byte, short>(scratch.Convert(data, 1, silent: true)).ToArray());
            Assert.Equal(new short[] { 32767, -32767 },
                MemoryMarshal.Cast<byte, short>(scratch.Convert(data, 1, silent: false)).ToArray());
        }
        finally { Marshal.FreeCoTaskMem(data); }
    }

    [Fact]
    public async Task FailedStartReleasesRunForRetry()
    {
        await using var destination = new PcmFrameBuffer();
        await using var capture = new ProcessLoopbackCaptureSource(new CaptureSelection.Process(-1, "Test player"));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => capture.StartAsync(destination, default));
            Assert.Contains("Test player", failure.Message);
            Assert.False(capture.IsRunning);
        }
    }
}
