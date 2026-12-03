using System.Runtime.InteropServices;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class DesktopTrackLoudnessTests
{
    [Fact]
    public async Task CompletedTrackLearnsAndAppliesOneGainOnlyOnItsCaptureRoute()
    {
        using var directory = new TemporaryDirectory();
        var saved = Path.Combine(directory.Path, "tracks.json");
        var processor = new DesktopTrackLoudness(saved, new(Enabled: true));
        FeedTrack(processor, discontinuity: false);
        await processor.EndCapture();
        Assert.True(File.Exists(saved));
        processor = new(saved, new(Enabled: true));

        var source = CreateFrame();
        var pcm = source.Bytes.ToArray();
        processor.Process(source, Metadata(0), "input:blackhole");
        var gain = processor.Status.GainDb;
        Assert.InRange(gain, -10, -2);
        Assert.NotEqual(pcm, source.Bytes);
        processor.Process(CreateFrame(1), Metadata(21), "input:blackhole");
        Assert.Equal(gain, processor.Status.GainDb);
        var other = CreateFrame(2);
        processor.Process(other, Metadata(42), "system:built-in");
        Assert.Equal(0, processor.Status.GainDb);
        Assert.Equal(pcm, other.Bytes);
        Assert.True(DesktopTrackLoudness.CalculateGain(-18, -35, 0.99) < 0);
    }

    [Fact]
    public async Task DropoutDisqualifiesLearningAndDefaultLeavesPcmUntouched()
    {
        using var directory = new TemporaryDirectory();
        var saved = Path.Combine(directory.Path, "tracks.json");
        var processor = new DesktopTrackLoudness(saved, new(Enabled: true));
        FeedTrack(processor, discontinuity: true);
        await processor.EndCapture();
        Assert.False(File.Exists(saved));
        processor = new(saved, new());
        var frame = CreateFrame();
        var pcm = frame.Bytes.ToArray();
        processor.Process(frame, Metadata(0), "input:blackhole");
        Assert.Equal(pcm, frame.Bytes);
    }

    private static void FeedTrack(DesktopTrackLoudness processor, bool discontinuity)
    {
        for (var index = 0; index < 938; index++)
        {
            var frame = CreateFrame(index) with { CaptureDiscontinuity = index == 100 && discontinuity };
            processor.Process(frame, Metadata(index * 1024L / 48), "input:blackhole");
        }
    }

    private static MiPlayMediaSnapshot Metadata(long position) => new("Song", "Artist", "Album", "Music", 20_000, position, true);

    private static PcmFrameRead CreateFrame(int index = 0)
    {
        var pcm = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
        var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        for (var frame = 0; frame < samples.Length / 2; frame++)
            samples[frame * 2] = samples[frame * 2 + 1] = (short)(8192 * Math.Sin(frame * Math.Tau / 48));
        return new(pcm, (ulong)(1_000_000 + index * 1_024_000L / 48));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("miplay-loudness-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
