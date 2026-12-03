using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class DesktopCastControlsTests
{
    [Fact]
    public async Task MasterVolumePreservesBalanceThroughZeroAndDoesNotTouchInactiveSpeakers()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetSelectedAsync("b", true);
        await c.SetVolumeAsync("a", 40); await c.SetVolumeAsync("b", 80);
        await c.SetMasterVolumeAsync(50);
        Assert.Equal(25, f.Session("a").Volume); Assert.Equal(50, f.Session("b").Volume);
        await c.SetMasterVolumeAsync(0);
        Assert.Equal(0, c.Snapshot.MasterVolume);
        await c.SetMasterVolumeAsync(60);
        Assert.Equal(30, f.Session("a").Volume); Assert.Equal(60, f.Session("b").Volume);
        Assert.Null(c.Snapshot.Speakers.Single(s => s.Id == "c").Volume);
        Assert.Equal(2, f.Sessions.Count);
        Assert.All(f.Sessions, s => Assert.False(s.Stopped));
    }

    [Fact]
    public async Task OfficialStereoPairIsOneVolumeTargetAndBothMembersReceiveOneWrite()
    {
        using var f = new Fixture();
        f.Discovery.Speakers = [SpeakerAt("a", "left"), SpeakerAt("b", "right"), SpeakerAt("c")];
        await using var c = f.Create(); await c.RefreshAsync();
        await c.SetGroupSelectedAsync("pair", true); await c.SetSelectedAsync("c", true);
        await c.SetGroupVolumeAsync("pair", 40); await c.SetVolumeAsync("c", 80);
        var before = f.Sessions.ToDictionary(s => s.Request!.Renderer.Udn, s => s.VolumeWrites);
        await c.SetMasterVolumeAsync(60);
        Assert.Equal(30, f.Session("a").Volume); Assert.Equal(30, f.Session("b").Volume);
        Assert.Equal(60, f.Session("c").Volume);
        Assert.All(f.Sessions, s => Assert.Equal(before[s.Request!.Renderer.Udn] + 1, s.VolumeWrites));
    }

    [Fact]
    public async Task UnknownVolumeIsSkippedAndMissingAcknowledgementDoesNotClaimSuccess()
    {
        using var f = new Fixture(); f.InitialVolume = null;
        await using var c = f.Create(); await c.RefreshAsync(); await c.SetSelectedAsync("a", true);
        Assert.False(c.Snapshot.CanAdjustMasterVolume); Assert.Null(c.Snapshot.MasterVolume);
        await c.SetMasterVolumeAsync(70); Assert.Equal(0, f.Session("a").VolumeWrites);
        f.Session("a").Volume = 30;
        Assert.True(c.Snapshot.CanAdjustMasterVolume);
        f.Session("a").MissingVolumeAck = true;
        await c.SetMasterVolumeAsync(60);
        Assert.Equal(30, c.Snapshot.Speakers.Single(s => s.Id == "a").Volume);
        Assert.False(c.Snapshot.CanAdjustMasterVolume);
        Assert.Equal("VolumeControl", c.Snapshot.Speakers.Single(s => s.Id == "a").Failure);
        Assert.False(f.Session("a").Stopped);
    }

    [Fact]
    public async Task SlowMasterVolumeWritesDropQueuedIntermediateTargetsAndPublishDesiredLevel()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values = new List<int>();
        f.Session("a").VolumeHandler = async v => { values.Add(v); if (v == 10) { entered.SetResult(); await release.Task; } };
        var first = c.SetMasterVolumeAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(10, c.Snapshot.MasterVolume);
        var middle = c.SetMasterVolumeAsync(20); var last = c.SetMasterVolumeAsync(30);
        release.SetResult(); await Task.WhenAll(first, middle, last).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { 10, 30 }, values);
        Assert.Equal(30, c.Snapshot.MasterVolume);
    }

    [Fact]
    public async Task SharedReceiverPauseIsBroadcastOnceAndPausedSessionsRemainControllableAndOnline()
    {
        var now = DateTimeOffset.UtcNow;
        using var f = new Fixture { SharedPlayback = true }; await using var c = f.Create(() => now);
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetSelectedAsync("b", true);
        Assert.True(c.Snapshot.CanControlPlayback);
        await c.SetPlaybackPausedAsync(true);
        Assert.Equal(1, f.Sessions.Sum(s => s.PlaybackWrites));
        Assert.True(c.Snapshot.PlaybackPaused);
        Assert.All(c.Snapshot.Speakers.Where(s => s.Selected), s => Assert.Equal("Paused", s.State));
        await c.SetVolumeAsync("a", 24); await c.SetDelayAsync("a", 250);
        Assert.Equal(24, f.Session("a").Volume); Assert.Equal(250, f.Session("a").Delay);
        now = now.AddMinutes(1); f.Discovery.Speakers = []; await c.RefreshAsync();
        Assert.All(c.Snapshot.Speakers.Where(s => s.Selected), s => Assert.True(s.Online));
        await c.SetPlaybackPausedAsync(false);
        Assert.Equal(2, f.Sessions.Sum(s => s.PlaybackWrites));
        Assert.False(c.Snapshot.PlaybackPaused);
        Assert.All(c.Snapshot.Speakers.Where(s => s.Selected), s => Assert.Equal("Casting", s.State));
        Assert.All(f.Sessions, s => Assert.False(s.Stopped));
    }

    [Fact]
    public async Task PausedCastingRejectsNewReceiversButAllowsRemovalAndStopClearsPauseIntent()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetPlaybackPausedAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SetSelectedAsync("b", true));
        Assert.Single(f.Sessions);
        await c.SetSelectedAsync("a", true); // Existing selection remains a no-op.
        await c.SetSelectedAsync("a", false);
        Assert.False(c.Snapshot.PlaybackPaused); Assert.False(c.Snapshot.CanControlPlayback);
        await c.SetSelectedAsync("b", true);
        Assert.Equal("Casting", c.Snapshot.Speakers.Single(s => s.Id == "b").State);
        Assert.False(f.Session("b").ReceiverPaused);
    }

    [Fact]
    public async Task MixedReceiverStatesOfferPauseAndDlnaDoesNotReceiveMiPlayPlaybackCommands()
    {
        using var f = new Fixture(); f.Discovery.Speakers = [SpeakerAt("a"), SpeakerAt("b"), SpeakerAt("c") with { Transport = "DLNA" }];
        await using var c = f.Create(); await c.SetDlnaEnabledAsync(true);
        foreach (var id in new[] { "a", "b", "c" }) await c.SetSelectedAsync(id, true);
        f.Session("a").Playback.Paused = true; f.Session("a").ReportStreaming();
        Assert.False(c.Snapshot.PlaybackPaused);
        await c.SetPlaybackPausedAsync(true);
        Assert.Equal(1, f.Session("a").PlaybackWrites); Assert.Equal(1, f.Session("b").PlaybackWrites);
        Assert.Equal(0, f.Session("c").PlaybackWrites);
        Assert.True(c.Snapshot.PlaybackPaused);
        Assert.Equal("Casting", c.Snapshot.Speakers.Single(s => s.Id == "c").State);
    }

    [Fact]
    public async Task StopCancelsPendingPlaybackControlWithoutResurrectingTheSession()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Session("a").PlaybackHandler = async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); };
        var pause = c.SetPlaybackPausedAsync(true); await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(c.Snapshot.PlaybackControlBusy);
        await c.StopAllAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause);
        Assert.False(c.Snapshot.PlaybackControlBusy); Assert.False(c.Snapshot.CanControlPlayback);
        Assert.Equal("Idle", c.Snapshot.Speakers.Single(s => s.Id == "a").State);
    }

    [Fact]
    public async Task HardwareVolumeBecomesTheBaselineForTheNextMasterAdjustment()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetSelectedAsync("b", true);
        await c.SetVolumeAsync("a", 40); await c.SetVolumeAsync("b", 80);
        f.Session("a").Volume = 20;
        await Eventually(() => f.Store.Load().Speakers!["a"].Volume == 20);
        await c.SetMasterVolumeAsync(40);
        Assert.Equal(10, f.Session("a").Volume); Assert.Equal(40, f.Session("b").Volume);
    }

    [Fact]
    public async Task ExternalReceiverResumeAllowsSelectingAnotherSpeaker()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetPlaybackPausedAsync(true);
        f.Session("a").Playback.Paused = false; f.Session("a").ReportStreaming();
        Assert.False(c.Snapshot.PlaybackPaused);
        await c.SetSelectedAsync("b", true);
        Assert.Equal(2, f.Sessions.Count);
        Assert.All(c.Snapshot.Speakers.Where(s => s.Selected), s => Assert.Equal("Casting", s.State));
    }

    [Fact]
    public async Task PartialPauseFailureKeepsHealthySessionsAndDoesNotClaimAllPaused()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetSelectedAsync("b", true);
        f.Session("b").PlaybackHandler = (_, _) => Task.FromException(new InvalidOperationException("receiver rejected pause"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SetPlaybackPausedAsync(true));
        Assert.False(c.Snapshot.PlaybackPaused); Assert.False(c.Snapshot.PlaybackControlBusy);
        Assert.Equal("Paused", c.Snapshot.Speakers.Single(s => s.Id == "a").State);
        Assert.Equal("Casting", c.Snapshot.Speakers.Single(s => s.Id == "b").State);
        Assert.All(f.Sessions, s => { Assert.False(s.Stopped); Assert.True(c.Snapshot.Speakers.Single(v => v.Id == s.Request!.Renderer.Udn).Selected); });
    }

    [Fact]
    public async Task ReceiverAlreadyConnectingMustFinishBeforeGlobalPause()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true);
        f.BlockNextStartup = true;
        var joining = c.SetSelectedAsync("b", true);
        await f.Session("b").StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(c.Snapshot.CanControlPlayback);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SetPlaybackPausedAsync(true));
        Assert.False(f.Session("a").ReceiverPaused);
        f.Session("b").StartupRelease.SetResult(); await joining;
        Assert.True(c.Snapshot.CanControlPlayback);
        await c.SetPlaybackPausedAsync(true);
        Assert.True(c.Snapshot.PlaybackPaused);
    }

    [Fact]
    public async Task DurationAdvancesWhilePausedAndResetsOnExplicitStart()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true);
        await c.SetPlaybackPausedAsync(true); await Task.Delay(35);
        var paused = c.Snapshot.Speakers.Single(s => s.Id == "a").Diagnostics!;
        Assert.True(paused.CastDurationSeconds > 0);
        await c.StopAllAsync();
        // CastService retains a frozen duration even when no terminal protocol snapshot is provided.
        await c.SetSelectedAsync("a", true);
        var restarted = c.Snapshot.Speakers.Single(s => s.Id == "a").Diagnostics!;
        Assert.True(restarted.CastDurationSeconds < paused.CastDurationSeconds);
        Assert.False(c.Snapshot.PlaybackPaused);
    }

    [Fact]
    public async Task ServiceDurationFreezesAfterStop()
    {
        using var platform = new Platform();
        var session = new Session(new());
        await using var service = new CastService(platform, new Discovery(), () => session, () => "fake");
        Assert.Null(service.CastDurationSeconds);
        await service.StartAsync(SpeakerAt("a"));
        await Task.Delay(20); await service.StopAsync();
        var duration = service.CastDurationSeconds;
        Assert.True(duration > 0);
        await Task.Delay(20);
        Assert.Equal(duration, service.CastDurationSeconds);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static Speaker SpeakerAt(string id, string? channel = null)
    {
        var uri = new Uri("http://192.0.2.1/"); var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
        return new(id, id, "", new(id, id, "", "", IPAddress.Parse("192.0.2.1"), uri, endpoint, endpoint, endpoint, ""),
            channel is null ? null : new(id, "", "pair", "Stereo", channel, channel == "left"));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("miplay-controls-");
        public readonly Platform Platform = new(); public readonly Discovery Discovery = new();
        public readonly List<Session> Sessions = [];
        public bool SharedPlayback, BlockNextStartup; public int? InitialVolume = 50;
        private readonly PlaybackState sharedPlayback = new();
        public DesktopStore Store => new(directory.FullName);
        public DesktopController Create(Func<DateTimeOffset>? now = null) => new(Platform, Discovery, new(directory.FullName),
            () => { var s = new Session(SharedPlayback ? sharedPlayback : new()) { Volume = InitialVolume, BlockStartup = BlockNextStartup }; BlockNextStartup = false; Sessions.Add(s); return s; }, () => "fake", now: now);
        public Session Session(string id) => Sessions.Last(s => s.Request?.Renderer.Udn == id);
        public void Dispose() => directory.Delete(true);
    }
    private sealed class Discovery : ISpeakerDiscovery
    {
        public IReadOnlyList<Speaker> Speakers = [SpeakerAt("a"), SpeakerAt("b"), SpeakerAt("c")];
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken t) => Task.FromResult(Speakers);
    }
    private sealed class Platform : IDesktopAudioPlatform
    {
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => new("default", "Default");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [GetDefaultOutputDevice()];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection s) => throw new NotSupportedException();
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
    private sealed class PlaybackState { public bool Paused; }
    private sealed class Session(PlaybackState playback) : ICastSession
    {
        public PlaybackState Playback => playback;
        public int? Volume; public int VolumeWrites, PlaybackWrites, Delay; public bool Stopped, MissingVolumeAck;
        public Func<int, Task>? VolumeHandler;
        public Func<bool, CancellationToken, Task>? PlaybackHandler;
        public bool BlockStartup;
        public readonly TaskCompletionSource StartupEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource StartupRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MiPlaySystemAudioRequest? Request;
        public int? ReceiverVolume => Volume;
        public bool SupportsPlaybackControl => true;
        public bool ReceiverPaused => playback.Paused;
        public object PlaybackControlIdentity => playback;
        public MiPlayCastDiagnostics Diagnostics { get; private set; } = new(MiPlayCastState.Idle, "");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
        public async Task StartAsync(MiPlaySystemAudioRequest r, CancellationToken t)
        { Request = r; StartupEntered.TrySetResult(); if (BlockStartup) await StartupRelease.Task.WaitAsync(t); ReportStreaming(); }
        public void ReportStreaming()
        {
            Diagnostics = new(MiPlayCastState.Streaming, "", ReceiverPaused: ReceiverPaused);
            DiagnosticsChanged?.Invoke(this, Diagnostics);
        }
        public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
        public async Task SetVolumeAsync(int volume, CancellationToken token)
        {
            VolumeWrites++;
            if (VolumeHandler is { } handler) await handler(volume);
            if (MissingVolumeAck) throw new MiPlayVolumeAcknowledgementTimeoutException(16);
            Volume = volume;
        }
        public Task SetCaptureAsync(CaptureSelection s, CancellationToken t) => Task.CompletedTask;
        public Task SetDelayAsync(int milliseconds, CancellationToken t) { Delay = milliseconds; return Task.CompletedTask; }
        public async Task SetPlaybackPausedAsync(bool paused, CancellationToken token)
        {
            PlaybackWrites++;
            if (PlaybackHandler is { } handler) await handler(paused, token);
            playback.Paused = paused; ReportStreaming();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
