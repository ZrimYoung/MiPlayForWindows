using System.Collections.Concurrent;
using System.Text.Json;
using DLNACast.Core.MiPlay;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class TheaterStreamingDiagnosticsTests
{
    [Fact]
    public void SamplesEachReceiverIndependentlyAtOneSecondBoundaries()
    {
        var first = new TheaterStreamingDiagnosticThrottle();
        var second = new TheaterStreamingDiagnosticThrottle();
        Assert.True(first.TrySample(Streaming(25), 0, 1000, out var epoch));
        Assert.Equal(1, epoch);
        Assert.True(second.TrySample(Streaming(25), 0, 1000, out _));
        for (var time = 1; time < 1000; time++)
            Assert.False(first.TrySample(Streaming(25 + time), time, 1000, out _));
        Assert.True(first.TrySample(Streaming(1025), 1000, 1000, out epoch));
        Assert.Equal(1, epoch);
        Assert.False(first.TrySample(Streaming(1026), 1001, 1000, out _));
    }

    [Fact]
    public void ReconnectAndCounterResetStartEpochsWithoutBypassingTheRateLimit()
    {
        var sampler = new TheaterStreamingDiagnosticThrottle();
        Assert.True(sampler.TrySample(Streaming(100), 0, 1000, out var epoch));
        Assert.Equal(1, epoch);
        Assert.False(sampler.TrySample(new(DesktopCastState.Error, "offline"), 100, 1000, out _));
        Assert.False(sampler.TrySample(new(DesktopCastState.Reconnecting, "retry"), 200, 1000, out _));
        Assert.False(sampler.TrySample(Streaming(0), 300, 1000, out epoch));
        Assert.Equal(2, epoch);
        Assert.True(sampler.TrySample(Streaming(25), 1000, 1000, out epoch));
        Assert.Equal(2, epoch);
        Assert.False(sampler.TrySample(Streaming(0), 1100, 1000, out epoch));
        Assert.Equal(3, epoch);
        Assert.True(sampler.TrySample(Streaming(25), 2000, 1000, out epoch));
        Assert.Equal(3, epoch);
    }

    [Fact]
    public void ConcurrentStatusUpdatesCannotExceedOneSamplePerInterval()
    {
        var sampler = new TheaterStreamingDiagnosticThrottle();
        var accepted = 0;
        Parallel.For(0, 1000, index =>
        {
            if (sampler.TrySample(Streaming(100), 5000, 1000, out _))
                Interlocked.Increment(ref accepted);
        });
        Assert.Equal(1, accepted);
    }

    [Fact]
    public async Task SlowDiagnosticDiskCannotBlockAudioAndQueueStaysBounded()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new ConcurrentQueue<string>();
        await using var writer = new TheaterStreamingDiagnosticWriter((_, message, _) =>
        {
            if (message == "first")
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            written.Enqueue(message);
        });
        writer.Enqueue("theater-audio", "first", Streaming(0));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            for (var index = 0; index < 1000; index++)
                writer.Enqueue("theater-audio", index.ToString(), Streaming(index));
            Assert.Empty(written);
        }
        finally { release.TrySetResult(); }
        await writer.DisposeAsync();
        Assert.Equal(TheaterStreamingDiagnosticWriter.Capacity + 1, written.Count);
        Assert.Equal("first", written.First());
        Assert.Equal("999", written.Last());
    }

    [Fact]
    public async Task SamplesKeepTheExistingSafeFieldsAndOneMegabyteRotation()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-theater-diagnostics-");
        try
        {
            var store = new DesktopStore(directory.FullName);
            var path = Path.Combine(directory.FullName, "diagnostics.jsonl");
            await File.WriteAllTextAsync(path, new string(' ', 1_000_001));
            var reading = Streaming(250) with
            {
                Diagnostics = new(MiPlayCastState.Streaming, "private track message", AccessUnits: 250,
                    ReceiverReportedLatencyMilliseconds: 830, ReceiverReportedRtpPacketCount: 510,
                    ReceiverReportAgeMilliseconds: 10, MaximumMediaSendGapMilliseconds: 25,
                    ProtocolEvidence: "private protocol bytes"),
            };
            await using (var writer = new TheaterStreamingDiagnosticWriter(store.Log))
                writer.Enqueue("theater-audio", "speaker=test;epoch=1;sampleTicks=123;tickFrequency=1000", reading);
            Assert.True(File.Exists(path + ".previous"));
            var text = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("private", text);
            using var sample = JsonDocument.Parse(text);
            Assert.Equal("theater-audio", sample.RootElement.GetProperty("category").GetString());
            Assert.Equal(250, sample.RootElement.GetProperty("AccessUnits").GetInt64());
            Assert.Equal(830, sample.RootElement.GetProperty("ReceiverReportedLatencyMilliseconds").GetInt32());
            Assert.Equal(25, sample.RootElement.GetProperty("MaximumMediaSendGapMilliseconds").GetDouble());
        }
        finally { directory.Delete(recursive: true); }
    }

    private static CastStatus Streaming(long accessUnits) => new(DesktopCastState.Casting, "playing",
        Diagnostics: new(MiPlayCastState.Streaming, "playing", AccessUnits: accessUnits));
}
