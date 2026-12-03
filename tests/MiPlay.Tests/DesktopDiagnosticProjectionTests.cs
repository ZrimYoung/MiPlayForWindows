using System.Text.Json;
using DLNACast.Core.MiPlay;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class DesktopDiagnosticProjectionTests
{
    [Fact]
    public void ReceiverPauseRemainsSeparateFromLiveStreamingTransport()
    {
        var source = new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "streaming",
            ReceiverReportedLatencyMilliseconds: 800, ReceiverReportedRtpPacketCount: 12345,
            ReceiverReportedBitrate: 320000, ReceiverPaused: true,
            LastError: "private-error-sentinel", ProtocolEvidence: "raw-protocol-sentinel");
        var projection = Assert.IsType<DesktopDiagnostic>(DesktopDiagnostic.From(source, 65.5));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(projection,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var value = json.RootElement;
        Assert.Equal("Streaming", value.GetProperty("transportState").GetString());
        Assert.True(value.GetProperty("receiverPaused").GetBoolean());
        Assert.Equal(800, value.GetProperty("receiverReportedLatencyMilliseconds").GetInt32());
        Assert.Equal(12345, value.GetProperty("receiverReportedRtpPacketCount").GetInt64());
        Assert.Equal(320000, value.GetProperty("receiverReportedBitrate").GetInt32());
        Assert.Equal(65.5, value.GetProperty("castDurationSeconds").GetDouble());
        Assert.DoesNotContain("private-error-sentinel", json.RootElement.GetRawText());
        Assert.DoesNotContain("raw-protocol-sentinel", json.RootElement.GetRawText());
    }

    [Fact]
    public void MissingReceiverFeedbackIsUnknownRatherThanZeroOrPlaying()
    {
        var projection = Assert.IsType<DesktopDiagnostic>(DesktopDiagnostic.From(
            new(MiPlayCastState.Streaming, "streaming")));
        Assert.Null(projection.ReceiverPaused);
        Assert.Null(projection.ReceiverReportedLatencyMilliseconds);
        Assert.Null(projection.ReceiverReportedRtpPacketCount);
        Assert.Null(projection.ReceiverReportedBitrate);
        Assert.Null(projection.CastDurationSeconds);
        Assert.Null(DesktopDiagnostic.From(null));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidMeasurementsCannotBeDisplayedAsValidReceiverFeedback(double duration)
    {
        var projection = Assert.IsType<DesktopDiagnostic>(DesktopDiagnostic.From(
            new(MiPlayCastState.Error, "ended", ReceiverReportedLatencyMilliseconds: -1,
                ReceiverReportedRtpPacketCount: -1, ReceiverReportedBitrate: -1), duration));
        Assert.Null(projection.CastDurationSeconds);
        Assert.Null(projection.ReceiverReportedLatencyMilliseconds);
        Assert.Null(projection.ReceiverReportedRtpPacketCount);
        Assert.Null(projection.ReceiverReportedBitrate);
    }

    [Fact]
    public void ExportedReceiverMetricsDoNotIncludeProtocolOrMediaContents()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-receiver-diagnostics-");
        try
        {
            var store = new DesktopStore(directory.FullName);
            store.Log("speaker", "paused", new CastStatus(DesktopCastState.Casting, "paused", Diagnostics:
                new(MiPlayCastState.Streaming, "live transport", ReceiverPaused: true,
                    ReceiverReportedLatencyMilliseconds: 1000, ReceiverReportedRtpPacketCount: 234,
                    ReceiverReportedBitrate: 256000, ProtocolEvidence: "raw-protocol-sentinel")));
            var log = File.ReadAllText(Path.Combine(directory.FullName, "diagnostics.jsonl"));
            using var json = JsonDocument.Parse(log);
            Assert.True(json.RootElement.GetProperty("ReceiverPaused").GetBoolean());
            Assert.Equal(1000, json.RootElement.GetProperty("ReceiverReportedLatencyMilliseconds").GetInt32());
            Assert.Equal(234, json.RootElement.GetProperty("ReceiverReportedRtpPacketCount").GetInt64());
            Assert.Equal(256000, json.RootElement.GetProperty("ReceiverReportedBitrate").GetInt32());
            Assert.DoesNotContain("raw-protocol-sentinel", log);
        }
        finally { directory.Delete(true); }
    }
}
