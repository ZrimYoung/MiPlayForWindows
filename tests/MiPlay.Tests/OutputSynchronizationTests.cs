using MiPlay.Desktop;

namespace MiPlay.Tests;

public sealed class OutputSynchronizationTests
{
    [Fact]
    public void PairAdjustmentsPreserveInternalOffsetAndDoNotMutateSavedProfile()
    {
        var original = new OutputSynchronization(1000, new() { ["speaker:left"] = -20, ["speaker:right"] = -15, ["speaker:reference"] = 0 });
        var adjusted = original.Adjust(["speaker:left", "speaker:right", "speaker:left"], -50);
        Assert.Equal(930, adjusted.Resolve("speaker:left", 0));
        Assert.Equal(935, adjusted.Resolve("speaker:right", 0));
        Assert.Equal(1000, adjusted.Resolve("speaker:reference", 0));
        Assert.Equal(980, original.Resolve("speaker:left", 0));
    }

    [Fact]
    public void InvalidAdvanceIsRejectedWithoutClampingAwayRelativeAlignment()
    {
        var original = new OutputSynchronization(1000, new() { ["speaker:a"] = -990, ["speaker:b"] = 0 });
        Assert.Throws<ArgumentException>(() => original.Adjust(["speaker:a"], -50));
        Assert.Equal(10, original.Resolve("speaker:a", 0));
        var largerBuffer = original with { BufferMilliseconds = 1100 };
        Assert.Equal(60, largerBuffer.Adjust(["speaker:a"], -50).Resolve("speaker:a", 0));
    }

    [Fact]
    public void StoreRoundTripKeepsStableIdsAndDifferentLocalEndpointsSeparate()
    {
        var path = Path.Combine(Path.GetTempPath(), "miplay-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DesktopStore(path);
            store.Save(new DesktopSettings { Synchronization = new(1000, new()
            {
                [OutputSynchronization.SpeakerKey("stable-id")] = -50,
                [OutputSynchronization.LocalKey("usb-device")] = 70
            }) });
            var loaded = store.Load().Synchronization.Copy();
            loaded.Validate();
            Assert.Equal(950, loaded.Resolve("speaker:STABLE-ID", 200));
            Assert.Equal(1070, loaded.Resolve("local:usb-device", 200));
            Assert.Equal(200, loaded.Resolve("local:hdmi-device", 200));
            Assert.Equal(200, loaded.Resolve("speaker:new-device", 200));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(2001, 0)]
    [InlineData(1000, int.MaxValue)]
    [InlineData(1000, -1001)]
    public void RejectsUnsafePersistedTiming(int buffer, int correction)
        => Assert.Throws<ArgumentException>(() => new OutputSynchronization(buffer, new() { ["speaker:a"] = correction }).Validate());
}
