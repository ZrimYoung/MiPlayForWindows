using MiPlay.Platform.Mac;

namespace MiPlay.Mac.Tests;

public sealed class VirtualInputCatalogTests
{
    [Fact]
    public void InputCatalogRequiresKnownVirtualUidAndKeepsFormatMetadata()
    {
        const string json = """
            [
              {"id":"BlackHole16ch_UID","name":"Renamed virtual input","channels":16,"sampleRate":96000,"virtualDevice":true},
              {"id":"BlackHole2ch_UID","name":"BlackHole 2ch","channels":2,"sampleRate":48000,"virtualDevice":true},
              {"id":"physical-mic","name":"BlackHole 16ch","channels":2,"sampleRate":48000,"virtualDevice":false},
              {"id":"BlackHole16ch_UID","name":"Unverified transport","channels":16,"sampleRate":48000,"virtualDevice":false},
              {"id":"BlackHole64ch_UID","name":"BlackHole 64ch","channels":64,"sampleRate":48000,"virtualDevice":true},
              {"id":"unknown-virtual","name":"Virtual Mic","channels":16,"sampleRate":48000,"virtualDevice":true}
            ]
            """;
        var devices = MacAudioPlatform.ParseSourcesJson(json, virtualInputsOnly: true);
        Assert.Equal(2, devices.Count);
        Assert.Equal("BlackHole16ch_UID", devices[0].Id);
        Assert.Equal(16, devices[0].Channels);
        Assert.Equal(96000, devices[0].SampleRate);
        Assert.All(devices, d => Assert.True(d.VirtualDevice));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"channels\":null,\"sampleRate\":null,\"virtualDevice\":true}")]
    [InlineData("{\"channels\":0,\"virtualDevice\":true}")]
    [InlineData("{\"channels\":16}")]
    public void MissingOrUnusableInputMetadataDoesNotSelectAnInput(string fields)
    {
        var metadata = fields.TrimEnd('}').TrimStart('{');
        var json = "[{\"id\":\"BlackHole16ch_UID\",\"name\":\"BlackHole 16ch\"" +
            (metadata.Length > 0 ? "," + metadata : "") + "}]";
        Assert.Empty(MacAudioPlatform.ParseSourcesJson(json, virtualInputsOnly: true));
    }

    [Fact]
    public void ExistingOutputAndProcessCatalogsRemainCompatibleWithoutInputMetadata()
    {
        var sources = MacAudioPlatform.ParseSourcesJson("[{\"id\":\"output\",\"name\":\"Speakers\"},{\"id\":\"process\",\"name\":\"Player\",\"processId\":123}]");
        Assert.Equal(2, sources.Count);
        Assert.Null(sources[0].Channels);
        Assert.Null(sources[0].SampleRate);
        Assert.Equal(123, sources[1].ProcessId);
    }
}
